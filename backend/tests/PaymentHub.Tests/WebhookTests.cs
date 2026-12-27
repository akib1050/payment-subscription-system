using Microsoft.EntityFrameworkCore;
using PaymentHub.Application;
using PaymentHub.Domain;

namespace PaymentHub.Tests;

public class WebhookTests : IDisposable
{
    private readonly TestDb _t = new();
    public void Dispose() => _t.Dispose();

    [Fact]
    public async Task Duplicate_delivery_is_stored_once()
    {
        var payload = TestDb.Event("evt_1", "customer.subscription.created", """{"id":"sub_1"}""");
        await using var db = _t.NewContext();
        var inbox = new WebhookInbox(db);

        Assert.Equal(InboxResult.Accepted, await inbox.ReceiveAsync(payload, default));
        Assert.Equal(InboxResult.Duplicate, await inbox.ReceiveAsync(payload, default));
        Assert.Equal(1, await db.WebhookEvents.CountAsync());
    }

    [Fact]
    public async Task Subscription_event_creates_the_local_subscription()
    {
        _t.Gateway.Subscriptions["sub_1"] = FakeGateway.Sub("sub_1", TestDb.CustomerId, "price_pro_monthly", SubscriptionStatus.Active);

        var evt = await _t.ProcessAsync(await _t.ReceiveAsync("evt_1", "customer.subscription.created", """{"id":"sub_1"}"""));

        Assert.Equal(WebhookEventStatus.Processed, evt.Status);
        await using var db = _t.NewContext();
        var sub = await db.Subscriptions.SingleAsync();
        Assert.Equal(SubscriptionStatus.Active, sub.Status);
        Assert.Equal(_t.Monthly.Id, sub.PriceId);
    }

    [Fact]
    public async Task Out_of_order_events_converge_on_the_providers_current_state()
    {
        // Stripe's truth: the subscription has already been canceled.
        _t.Gateway.Subscriptions["sub_1"] = FakeGateway.Sub("sub_1", TestDb.CustomerId, "price_pro_monthly", SubscriptionStatus.Canceled, endedAt: DateTimeOffset.UtcNow);

        // The newer "deleted" event is delivered first, then a stale "updated" event claiming it is active.
        await _t.ProcessAsync(await _t.ReceiveAsync("evt_2", "customer.subscription.deleted", """{"id":"sub_1","status":"canceled"}"""));
        await _t.ProcessAsync(await _t.ReceiveAsync("evt_1", "customer.subscription.updated", """{"id":"sub_1","status":"active"}""", DateTimeOffset.UtcNow.AddMinutes(-5)));

        await using var db = _t.NewContext();
        Assert.Equal(SubscriptionStatus.Canceled, (await db.Subscriptions.SingleAsync()).Status);
    }

    [Fact]
    public async Task Invoice_arriving_before_its_subscription_and_payment_is_linked_once_they_exist()
    {
        _t.Gateway.Subscriptions["sub_1"] = FakeGateway.Sub("sub_1", TestDb.CustomerId, "price_pro_monthly", SubscriptionStatus.Active);
        _t.Gateway.Invoices["in_1"] = FakeGateway.Inv("in_1", TestDb.CustomerId, "sub_1", InvoiceStatus.Paid, 4900, "pi_1");
        _t.Gateway.Payments["pi_1"] = FakeGateway.Pay("pi_1", TestDb.CustomerId, 4900, PaymentStatus.Succeeded);

        // invoice.paid overtakes both customer.subscription.created and payment_intent.succeeded.
        await _t.ProcessAsync(await _t.ReceiveAsync("evt_1", "invoice.paid", """{"id":"in_1"}"""));
        await _t.ProcessAsync(await _t.ReceiveAsync("evt_2", "payment_intent.succeeded", """{"id":"pi_1"}"""));

        await using var db = _t.NewContext();
        var invoice = await db.Invoices.Include(i => i.Lines).SingleAsync();
        var payment = await db.Payments.SingleAsync();
        Assert.Equal((await db.Subscriptions.SingleAsync()).Id, invoice.SubscriptionId);
        Assert.Equal(invoice.Id, payment.InvoiceId);
        Assert.Single(invoice.Lines);
    }

    [Fact]
    public async Task Payment_arriving_before_its_invoice_is_linked_when_the_invoice_arrives()
    {
        _t.Gateway.Invoices["in_1"] = FakeGateway.Inv("in_1", TestDb.CustomerId, null, InvoiceStatus.Paid, 4900, "pi_1");
        _t.Gateway.Payments["pi_1"] = FakeGateway.Pay("pi_1", TestDb.CustomerId, 4900, PaymentStatus.Succeeded);

        await _t.ProcessAsync(await _t.ReceiveAsync("evt_1", "payment_intent.succeeded", """{"id":"pi_1"}"""));
        await _t.ProcessAsync(await _t.ReceiveAsync("evt_2", "invoice.paid", """{"id":"in_1"}"""));

        await using var db = _t.NewContext();
        Assert.Equal((await db.Invoices.SingleAsync()).Id, (await db.Payments.SingleAsync()).InvoiceId);
    }

    [Fact]
    public async Task Replaying_the_same_object_through_different_events_does_not_duplicate_rows()
    {
        _t.Gateway.Invoices["in_1"] = FakeGateway.Inv("in_1", TestDb.CustomerId, null, InvoiceStatus.Paid, 4900, null);

        await _t.ProcessAsync(await _t.ReceiveAsync("evt_1", "invoice.finalized", """{"id":"in_1"}"""));
        await _t.ProcessAsync(await _t.ReceiveAsync("evt_2", "invoice.paid", """{"id":"in_1"}"""));

        await using var db = _t.NewContext();
        Assert.Equal(1, await db.Invoices.CountAsync());
        Assert.Equal(1, await db.InvoiceLines.CountAsync());
    }

    [Fact]
    public async Task Refund_event_records_the_refund_and_updates_the_payment()
    {
        _t.Gateway.Payments["pi_1"] = FakeGateway.Pay("pi_1", TestDb.CustomerId, 4900, PaymentStatus.Succeeded);
        await _t.ProcessAsync(await _t.ReceiveAsync("evt_1", "payment_intent.succeeded", """{"id":"pi_1"}"""));

        await _t.Gateway.RefundAsync("pi_1", 1000, "requested_by_customer", "k", default);
        var refundEvent = await _t.ReceiveAsync("evt_2", "charge.refunded", """{"id":"ch_pi_1","payment_intent":"pi_1"}""");
        await _t.ProcessAsync(refundEvent);

        // Redelivery through the admin replay path must not add a second refund row.
        await using (var db = _t.NewContext()) await _t.Processor(db).RequeueAsync(refundEvent, default);
        await _t.ProcessAsync(refundEvent);

        await using var check = _t.NewContext();
        var payment = await check.Payments.Include(p => p.Refunds).SingleAsync();
        Assert.Equal(PaymentStatus.PartiallyRefunded, payment.Status);
        Assert.Equal(1000, payment.AmountRefunded);
        Assert.Single(payment.Refunds);
    }

    [Fact]
    public async Task Failing_handler_is_retried_with_backoff_then_dead_lettered()
    {
        _t.Gateway.Subscriptions["sub_1"] = FakeGateway.Sub("sub_1", TestDb.CustomerId, "price_pro_monthly", SubscriptionStatus.Active);
        _t.Gateway.FailReads = 100;
        var id = await _t.ReceiveAsync("evt_1", "customer.subscription.updated", """{"id":"sub_1"}""");

        var evt = await _t.ProcessAsync(id);
        Assert.Equal(WebhookEventStatus.Failed, evt.Status);
        Assert.Equal(1, evt.Attempts);
        Assert.True(evt.NextAttemptAt > DateTimeOffset.UtcNow);
        Assert.Contains("outage", evt.LastError);

        // Not due yet: the backoff window keeps the worker from hammering a failing provider.
        await using (var db = _t.NewContext()) Assert.Equal(0, await _t.Processor(db).ProcessDueAsync(default));

        for (var attempt = 2; attempt <= _t.Options.WebhookMaxAttempts; attempt++)
        {
            await MakeDueAsync(id);
            evt = await _t.ProcessAsync(id);
        }
        Assert.Equal(WebhookEventStatus.DeadLetter, evt.Status);
        Assert.Equal(_t.Options.WebhookMaxAttempts, evt.Attempts);

        // An admin replays it after the outage is over.
        _t.Gateway.FailReads = 0;
        await using (var db = _t.NewContext()) Assert.True(await _t.Processor(db).RequeueAsync(id, default));
        evt = await _t.ProcessAsync(id);
        Assert.Equal(WebhookEventStatus.Processed, evt.Status);
        Assert.Null(evt.LastError);
    }

    [Fact]
    public async Task Unhandled_event_types_are_marked_ignored()
    {
        var evt = await _t.ProcessAsync(await _t.ReceiveAsync("evt_1", "customer.created", """{"id":"cus_1"}"""));
        Assert.Equal(WebhookEventStatus.Ignored, evt.Status);
    }

    [Fact]
    public async Task An_event_can_only_be_claimed_once()
    {
        _t.Gateway.Subscriptions["sub_1"] = FakeGateway.Sub("sub_1", TestDb.CustomerId, "price_pro_monthly", SubscriptionStatus.Active);
        var id = await _t.ReceiveAsync("evt_1", "customer.subscription.created", """{"id":"sub_1"}""");

        await using var db = _t.NewContext();
        Assert.True(await _t.Processor(db).ProcessAsync(id, default));
        Assert.False(await _t.Processor(db).ProcessAsync(id, default));
        Assert.Equal(1, (await db.WebhookEvents.AsNoTracking().SingleAsync()).Attempts);
    }

    [Fact]
    public async Task Events_for_unknown_customers_are_skipped_without_failing()
    {
        _t.Gateway.Subscriptions["sub_x"] = FakeGateway.Sub("sub_x", "cus_someone_else", "price_pro_monthly", SubscriptionStatus.Active);
        var evt = await _t.ProcessAsync(await _t.ReceiveAsync("evt_1", "customer.subscription.created", """{"id":"sub_x"}"""));

        Assert.Equal(WebhookEventStatus.Processed, evt.Status);
        await using var db = _t.NewContext();
        Assert.Equal(0, await db.Subscriptions.CountAsync());
    }

    private async Task MakeDueAsync(Guid id)
    {
        await using var db = _t.NewContext();
        await db.WebhookEvents.Where(e => e.Id == id).ExecuteUpdateAsync(s => s.SetProperty(e => e.NextAttemptAt, (DateTimeOffset?)null));
    }
}
