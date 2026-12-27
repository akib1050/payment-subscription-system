using Microsoft.EntityFrameworkCore;
using PaymentHub.Application;
using PaymentHub.Domain;

namespace PaymentHub.Tests;

public class MetricsTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 0, 0, 0, TimeSpan.Zero);
    private static readonly Price Monthly = new() { Amount = 4900, Interval = BillingInterval.Month, LookupKey = "m" };
    private static readonly Price Yearly = new() { Amount = 49000, Interval = BillingInterval.Year, LookupKey = "y" };

    private static Subscription Sub(Price price, int startedDaysAgo, int? endedDaysAgo = null, int? trialEndsInDays = null,
        SubscriptionStatus status = SubscriptionStatus.Active) => new()
    {
        StripeSubscriptionId = Guid.NewGuid().ToString(), Price = price, Status = status,
        CreatedAt = Now.AddDays(-startedDaysAgo),
        EndedAt = endedDaysAgo is null ? null : Now.AddDays(-endedDaysAgo.Value),
        TrialEnd = trialEndsInDays is null ? null : Now.AddDays(trialEndsInDays.Value),
    };

    [Fact]
    public void Yearly_prices_are_normalised_to_a_month() => Assert.Equal(4083, Yearly.MonthlyAmount);

    [Fact]
    public void Mrr_counts_only_subscriptions_paying_at_that_moment()
    {
        Subscription[] subs =
        [
            Sub(Monthly, startedDaysAgo: 40),                                   // paying
            Sub(Yearly, startedDaysAgo: 10),                                    // paying, normalised
            Sub(Monthly, startedDaysAgo: 40, endedDaysAgo: 5),                  // churned
            Sub(Monthly, startedDaysAgo: 2, trialEndsInDays: 5),                // still in trial
            Sub(Monthly, startedDaysAgo: 1, status: SubscriptionStatus.Incomplete), // never paid
        ];

        Assert.Equal(4900 + 4083, MetricsCalculator.MrrAt(subs, Now));
        // Twenty days ago the yearly one had not started and the churned one was still paying.
        Assert.Equal(4900 + 4900, MetricsCalculator.MrrAt(subs, Now.AddDays(-20)));
    }

    [Fact]
    public void Churn_rate_is_the_share_of_starting_subscribers_lost_in_the_period()
    {
        Subscription[] subs =
        [
            Sub(Monthly, 60), Sub(Monthly, 60), Sub(Monthly, 60),
            Sub(Monthly, 60, endedDaysAgo: 10),
            Sub(Monthly, 5),   // started inside the period: not in the denominator
        ];
        Assert.Equal(25.0m, MetricsCalculator.ChurnRate(subs, Now.AddDays(-30), Now));
        Assert.Equal(0m, MetricsCalculator.ChurnRate([], Now.AddDays(-30), Now));
    }

    [Fact]
    public void Kpi_change_is_null_without_a_baseline()
    {
        Assert.Null(new Kpi(10, 0).ChangePercent);
        Assert.Equal(25.0m, new Kpi(125, 100).ChangePercent);
        Assert.Equal(-50.0m, new Kpi(50, 100).ChangePercent);
    }

    [Theory]
    [InlineData(4900, 0, PaymentStatus.Succeeded)]
    [InlineData(4900, 1000, PaymentStatus.PartiallyRefunded)]
    [InlineData(4900, 4900, PaymentStatus.Refunded)]
    public void Refunds_determine_the_effective_payment_status(long amount, long refunded, PaymentStatus expected) =>
        Assert.Equal(expected, BillingSync.EffectiveStatus(FakeGateway.Pay("pi", "cus", amount, PaymentStatus.Succeeded, refunded)));

    [Fact]
    public void Backoff_grows_exponentially()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), WebhookProcessor.Backoff(1));
        Assert.Equal(TimeSpan.FromSeconds(40), WebhookProcessor.Backoff(3));
    }
}

public class SubscriptionServiceTests : IDisposable
{
    private readonly TestDb _t = new();
    public void Dispose() => _t.Dispose();

    [Fact]
    public async Task Checkout_creates_a_subscription_and_forwards_a_derived_idempotency_key()
    {
        await using var db = _t.NewContext();
        var result = await _t.Subscriptions(db).StartCheckoutAsync(_t.User.Id, _t.Monthly.Id, null, "client-key-1", default);

        Assert.Equal("payment", result.IntentType);
        Assert.NotNull(result.ClientSecret);
        Assert.Contains($"checkout:{_t.User.Id}:client-key-1", _t.Gateway.IdempotencyKeys);
        Assert.Equal(SubscriptionStatus.Incomplete, (await db.Subscriptions.SingleAsync()).Status);
    }

    [Fact]
    public async Task Retrying_checkout_with_the_same_key_does_not_create_a_second_subscription()
    {
        await using (var db = _t.NewContext()) await _t.Subscriptions(db).StartCheckoutAsync(_t.User.Id, _t.Monthly.Id, null, "same-key", default);

        // The provider returns the original subscription for the same key, and it must not be voided.
        await using (var db = _t.NewContext()) await _t.Subscriptions(db).StartCheckoutAsync(_t.User.Id, _t.Monthly.Id, null, "same-key", default);

        Assert.Equal(1, _t.Gateway.SubscriptionsCreated);
        Assert.Equal(SubscriptionStatus.Incomplete, _t.Gateway.Subscriptions.Values.Single().Status);
    }

    [Fact]
    public async Task Starting_a_new_checkout_voids_the_abandoned_one()
    {
        await using (var db = _t.NewContext()) await _t.Subscriptions(db).StartCheckoutAsync(_t.User.Id, _t.Monthly.Id, null, "first", default);
        await using (var db = _t.NewContext()) await _t.Subscriptions(db).StartCheckoutAsync(_t.User.Id, _t.Yearly.Id, null, "second", default);

        await using var check = _t.NewContext();
        var statuses = (await check.Subscriptions.ToListAsync()).Select(s => s.Status).Order().ToList();
        Assert.Equal([SubscriptionStatus.Incomplete, SubscriptionStatus.Canceled], statuses);
    }

    [Fact]
    public async Task Checkout_is_rejected_when_the_customer_already_has_an_active_subscription()
    {
        await ActivateAsync();
        await using var db = _t.NewContext();
        var ex = await Assert.ThrowsAsync<AppException>(() => _t.Subscriptions(db).StartCheckoutAsync(_t.User.Id, _t.Yearly.Id, null, "k2", default));
        Assert.Equal(409, ex.StatusCode);
        Assert.Equal(1, _t.Gateway.SubscriptionsCreated);
    }

    [Fact]
    public async Task Trial_is_only_offered_to_first_time_subscribers()
    {
        _t.Options.TrialDays = 7;
        await using (var db = _t.NewContext())
        {
            var first = await _t.Subscriptions(db).StartCheckoutAsync(_t.User.Id, _t.Monthly.Id, null, "k1", default);
            Assert.Equal("setup", first.IntentType);
        }
        Assert.Equal(7, _t.Gateway.LastTrialDays);

        // The trial subscription ends; subscribing again must not grant another trial.
        var subId = _t.Gateway.Subscriptions.Keys.Single();
        await using (var db = _t.NewContext()) await _t.Sync(db).ApplyAsync(await _t.Gateway.CancelNowAsync(subId, "c", default), default);
        await using (var db = _t.NewContext()) await _t.Subscriptions(db).StartCheckoutAsync(_t.User.Id, _t.Monthly.Id, null, "k2", default);
        Assert.Equal(0, _t.Gateway.LastTrialDays);
    }

    [Fact]
    public async Task Plan_can_be_changed_cancelled_and_resumed()
    {
        await ActivateAsync();
        await using var db = _t.NewContext();
        var service = _t.Subscriptions(db);

        var changed = await service.ChangePlanAsync(_t.User.Id, _t.Yearly.Id, "k", default);
        Assert.Equal(BillingInterval.Year, changed.Price.Interval);
        await Assert.ThrowsAsync<AppException>(() => service.ChangePlanAsync(_t.User.Id, _t.Yearly.Id, "k2", default));

        Assert.True((await service.SetCancelAtPeriodEndAsync(_t.User.Id, true, "k3", default)).CancelAtPeriodEnd);
        Assert.False((await service.SetCancelAtPeriodEndAsync(_t.User.Id, false, "k4", default)).CancelAtPeriodEnd);
    }

    [Fact]
    public async Task Refund_cannot_exceed_the_remaining_amount()
    {
        _t.Gateway.Payments["pi_1"] = FakeGateway.Pay("pi_1", TestDb.CustomerId, 4900, PaymentStatus.Succeeded);
        await using var db = _t.NewContext();
        var payment = (await _t.Sync(db).SyncPaymentAsync("pi_1", default))!;
        var admin = new AdminService(db, _t.Gateway, _t.Sync(db));

        Assert.Equal(400, (await Assert.ThrowsAsync<AppException>(() => admin.RefundAsync(_t.User.Id, payment.Id, 5000, null, "k1", default))).StatusCode);

        var refunded = await admin.RefundAsync(_t.User.Id, payment.Id, 4000, "duplicate", "k2", default);
        Assert.Equal(PaymentStatus.PartiallyRefunded, refunded.Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<AppException>(() => admin.RefundAsync(_t.User.Id, payment.Id, 1000, null, "k3", default))).StatusCode);

        var full = await admin.RefundAsync(_t.User.Id, payment.Id, null, null, "k4", default);
        Assert.Equal(PaymentStatus.Refunded, full.Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<AppException>(() => admin.RefundAsync(_t.User.Id, payment.Id, null, null, "k5", default))).StatusCode);
        Assert.Equal(2, await db.AuditLogs.CountAsync());
    }

    private async Task ActivateAsync()
    {
        await using var db = _t.NewContext();
        await _t.Subscriptions(db).StartCheckoutAsync(_t.User.Id, _t.Monthly.Id, null, "k1", default);
        var id = _t.Gateway.Subscriptions.Keys.Single();
        _t.Gateway.Subscriptions[id] = _t.Gateway.Subscriptions[id] with { Status = SubscriptionStatus.Active };
        await _t.Sync(db).SyncSubscriptionAsync(id, default);
    }
}
