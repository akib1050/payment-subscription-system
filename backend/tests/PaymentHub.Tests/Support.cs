using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PaymentHub.Application;
using PaymentHub.Domain;
using PaymentHub.Infrastructure;

namespace PaymentHub.Tests;

/// <summary>In-memory stand-in for Stripe. It holds the "provider's current state" that sync reads back.</summary>
public class FakeGateway : IPaymentGateway
{
    public ConcurrentDictionary<string, SubscriptionSnapshot> Subscriptions { get; } = new();
    public ConcurrentDictionary<string, InvoiceSnapshot> Invoices { get; } = new();
    public ConcurrentDictionary<string, PaymentSnapshot> Payments { get; } = new();
    public ConcurrentDictionary<string, RefundSnapshot> Refunds { get; } = new();
    public ConcurrentBag<string> IdempotencyKeys { get; } = [];

    private readonly ConcurrentDictionary<string, CreateSubscriptionResult> _createdByKey = new();
    private int _sequence;
    private int _subscriptionsCreated;
    private int _customersCreated;

    /// <summary>Number of upcoming read calls that should throw, to simulate provider outages.</summary>
    public int FailReads;
    public TimeSpan CreateDelay = TimeSpan.Zero;
    public int SubscriptionsCreated => _subscriptionsCreated;
    public int CustomersCreated => _customersCreated;
    public int LastTrialDays { get; private set; }

    public bool IsConfigured => true;
    public bool VerifyWebhookSignature(string payload, string signatureHeader) => signatureHeader == "valid";

    private string NextId(string prefix) => $"{prefix}_{Interlocked.Increment(ref _sequence)}";

    private void MaybeFail()
    {
        if (FailReads <= 0) return;
        FailReads--;
        throw new InvalidOperationException("Simulated provider outage");
    }

    public static SubscriptionSnapshot Sub(string id, string customerId, string priceId, SubscriptionStatus status,
        DateTimeOffset? created = null, DateTimeOffset? endedAt = null) =>
        new(id, customerId, priceId, status, created ?? DateTimeOffset.UtcNow, (created ?? DateTimeOffset.UtcNow).AddMonths(1),
            false, null, endedAt, endedAt, "pm_1", null, created ?? DateTimeOffset.UtcNow);

    public static InvoiceSnapshot Inv(string id, string customerId, string? subscriptionId, InvoiceStatus status, long amount, string? paymentIntentId) =>
        new(id, customerId, subscriptionId, "INV-" + id, status, amount, status == InvoiceStatus.Paid ? amount : 0, amount, amount, "usd",
            "subscription_create", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMonths(1), null, null, paymentIntentId, DateTimeOffset.UtcNow,
            status == InvoiceStatus.Paid ? DateTimeOffset.UtcNow : null, [new InvoiceLineSnapshot("Pro plan", amount, 1)]);

    public static PaymentSnapshot Pay(string id, string customerId, long amount, PaymentStatus status, long refunded = 0) =>
        new(id, customerId, "ch_" + id, amount, refunded, "usd", status, null, "visa", "4242", null, null, DateTimeOffset.UtcNow);

    public Task<CatalogPrice> EnsurePriceAsync(EnsurePriceRequest r, CancellationToken ct) =>
        Task.FromResult(new CatalogPrice("prod_" + r.PlanKey, "price_" + r.LookupKey));

    public Task<string> CreateCustomerAsync(Guid userId, string email, string name, string idempotencyKey, CancellationToken ct)
    {
        IdempotencyKeys.Add(idempotencyKey);
        Interlocked.Increment(ref _customersCreated);
        return Task.FromResult("cus_" + userId.ToString("N"));
    }

    public async Task<CreateSubscriptionResult> CreateSubscriptionAsync(CreateSubscriptionRequest r, string idempotencyKey, CancellationToken ct)
    {
        IdempotencyKeys.Add(idempotencyKey);
        if (CreateDelay > TimeSpan.Zero) await Task.Delay(CreateDelay, ct);
        // Like Stripe: the same idempotency key returns the original result instead of creating again.
        return _createdByKey.GetOrAdd(idempotencyKey, _ =>
        {
            Interlocked.Increment(ref _subscriptionsCreated);
            LastTrialDays = r.TrialDays;
            var sub = Sub(NextId("sub"), r.CustomerId, r.PriceId, r.TrialDays > 0 ? SubscriptionStatus.Trialing : SubscriptionStatus.Incomplete);
            Subscriptions[sub.Id] = sub;
            return new CreateSubscriptionResult(sub, "secret_" + sub.Id, r.TrialDays > 0 ? "setup" : "payment");
        });
    }

    public Task<SubscriptionSnapshot?> GetSubscriptionAsync(string id, CancellationToken ct)
    {
        MaybeFail();
        return Task.FromResult(Subscriptions.GetValueOrDefault(id));
    }

    public Task<SubscriptionSnapshot> ChangePriceAsync(string id, string newPriceId, string idempotencyKey, CancellationToken ct)
    {
        IdempotencyKeys.Add(idempotencyKey);
        return Task.FromResult(Subscriptions[id] = Subscriptions[id] with { PriceId = newPriceId });
    }

    public Task<ProrationPreview> PreviewPriceChangeAsync(string customerId, string subscriptionId, string newPriceId, CancellationToken ct) =>
        Task.FromResult(new ProrationPreview(1500, 4900, "usd", DateTimeOffset.UtcNow.AddMonths(1), []));

    public Task<SubscriptionSnapshot> SetCancelAtPeriodEndAsync(string id, bool cancel, string idempotencyKey, CancellationToken ct)
    {
        IdempotencyKeys.Add(idempotencyKey);
        return Task.FromResult(Subscriptions[id] = Subscriptions[id] with { CancelAtPeriodEnd = cancel });
    }

    public Task<SubscriptionSnapshot> CancelNowAsync(string id, string idempotencyKey, CancellationToken ct)
    {
        IdempotencyKeys.Add(idempotencyKey);
        var now = DateTimeOffset.UtcNow;
        return Task.FromResult(Subscriptions[id] = Subscriptions[id] with { Status = SubscriptionStatus.Canceled, CanceledAt = now, EndedAt = now });
    }

    public Task<InvoiceSnapshot?> GetInvoiceAsync(string id, CancellationToken ct)
    {
        MaybeFail();
        return Task.FromResult(Invoices.GetValueOrDefault(id));
    }

    public Task<InvoiceSnapshot> PayInvoiceAsync(string id, string idempotencyKey, CancellationToken ct)
    {
        IdempotencyKeys.Add(idempotencyKey);
        var i = Invoices[id];
        return Task.FromResult(Invoices[id] = i with { Status = InvoiceStatus.Paid, AmountPaid = i.AmountDue, PaidAt = DateTimeOffset.UtcNow });
    }

    public Task<PaymentSnapshot?> GetPaymentAsync(string id, CancellationToken ct)
    {
        MaybeFail();
        return Task.FromResult(Payments.GetValueOrDefault(id));
    }

    public Task<IReadOnlyList<RefundSnapshot>> ListRefundsAsync(string paymentIntentId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RefundSnapshot>>(Refunds.Values.Where(r => r.PaymentIntentId == paymentIntentId).ToList());

    public Task<RefundSnapshot> RefundAsync(string paymentIntentId, long? amount, string? reason, string idempotencyKey, CancellationToken ct)
    {
        IdempotencyKeys.Add(idempotencyKey);
        var payment = Payments[paymentIntentId];
        var refund = new RefundSnapshot(NextId("re"), paymentIntentId, amount ?? payment.Amount - payment.AmountRefunded, reason, RefundStatus.Succeeded, DateTimeOffset.UtcNow);
        Refunds[refund.Id] = refund;
        Payments[paymentIntentId] = payment with { AmountRefunded = payment.AmountRefunded + refund.Amount };
        return Task.FromResult(refund);
    }

    public Task<string> CreateSetupIntentAsync(string customerId, string idempotencyKey, CancellationToken ct) => Task.FromResult("seti_secret");
    public Task<IReadOnlyList<PaymentMethodSummary>> ListPaymentMethodsAsync(string customerId, CancellationToken ct) => Task.FromResult<IReadOnlyList<PaymentMethodSummary>>([]);
    public Task SetDefaultPaymentMethodAsync(string customerId, string paymentMethodId, string? subscriptionId, CancellationToken ct) => Task.CompletedTask;
    public Task DetachPaymentMethodAsync(string customerId, string paymentMethodId, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>A real relational database (SQLite in memory) so unique constraints behave as in production.</summary>
public sealed class TestDb : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public const string CustomerId = "cus_test";
    public FakeGateway Gateway { get; } = new();
    public User User { get; }
    public Price Monthly { get; }
    public Price Yearly { get; }
    public BillingOptions Options { get; } = new() { TrialDays = 0, WebhookMaxAttempts = 3 };

    public TestDb()
    {
        _connection.Open();
        using var db = NewContext();
        db.Database.EnsureCreated();

        User = new User { Email = "ada@example.com", FullName = "Ada Lovelace", StripeCustomerId = CustomerId };
        var plan = new Plan { Key = "pro", Name = "Pro" };
        Monthly = new Price { Plan = plan, Amount = 4900, Interval = BillingInterval.Month, LookupKey = "pro_monthly", StripePriceId = "price_pro_monthly" };
        Yearly = new Price { Plan = plan, Amount = 49000, Interval = BillingInterval.Year, LookupKey = "pro_yearly", StripePriceId = "price_pro_yearly" };
        db.AddRange(User, plan, Monthly, Yearly);
        db.SaveChanges();
    }

    public AppDbContext NewContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);

    public BillingSync Sync(AppDbContext db) => new(db, Gateway, NullLogger<BillingSync>.Instance);
    public WebhookProcessor Processor(AppDbContext db) => new(db, Sync(db), Microsoft.Extensions.Options.Options.Create(Options), NullLogger<WebhookProcessor>.Instance);
    public SubscriptionService Subscriptions(AppDbContext db) => new(db, Gateway, Sync(db), Microsoft.Extensions.Options.Options.Create(Options));

    /// <summary>Builds a Stripe-shaped event envelope.</summary>
    public static string Event(string eventId, string type, string objectJson, DateTimeOffset? created = null) =>
        "{\"id\":\"" + eventId + "\",\"type\":\"" + type + "\",\"created\":" + (created ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds()
        + ",\"data\":{\"object\":" + objectJson + "}}";

    public async Task<Guid> ReceiveAsync(string eventId, string type, string objectJson, DateTimeOffset? created = null)
    {
        await using var db = NewContext();
        await new WebhookInbox(db).ReceiveAsync(Event(eventId, type, objectJson, created), default);
        return await db.WebhookEvents.Where(e => e.StripeEventId == eventId).Select(e => e.Id).SingleAsync();
    }

    public async Task<WebhookEvent> ProcessAsync(Guid id)
    {
        await using var db = NewContext();
        await Processor(db).ProcessAsync(id, default);
        return await db.WebhookEvents.AsNoTracking().SingleAsync(e => e.Id == id);
    }

    public void Dispose() => _connection.Dispose();
}
