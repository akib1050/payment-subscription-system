namespace PaymentHub.Domain;

// All money is stored as integer minor units (cents) plus an ISO currency code.

public class User
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Email { get; set; }
    public required string FullName { get; set; }
    public string PasswordHash { get; set; } = "";
    public UserRole Role { get; set; } = UserRole.Customer;
    public string? StripeCustomerId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class Plan
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Key { get; set; }
    public required string Name { get; set; }
    public string Description { get; set; } = "";
    public List<string> Features { get; set; } = [];
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public string? StripeProductId { get; set; }
    public List<Price> Prices { get; set; } = [];
}

public class Price
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PlanId { get; set; }
    public Plan Plan { get; set; } = null!;
    public long Amount { get; set; }
    public string Currency { get; set; } = "usd";
    public BillingInterval Interval { get; set; }
    public required string LookupKey { get; set; }
    public string? StripePriceId { get; set; }

    /// <summary>Amount normalised to one month, used for MRR.</summary>
    public long MonthlyAmount => Interval == BillingInterval.Year ? (long)Math.Round(Amount / 12m) : Amount;
}

public class Subscription
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public Guid PriceId { get; set; }
    public Price Price { get; set; } = null!;
    public required string StripeSubscriptionId { get; set; }
    public SubscriptionStatus Status { get; set; }
    public DateTimeOffset CurrentPeriodStart { get; set; }
    public DateTimeOffset CurrentPeriodEnd { get; set; }
    public bool CancelAtPeriodEnd { get; set; }
    public DateTimeOffset? TrialEnd { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public string? DefaultPaymentMethodId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Optimistic concurrency token (PostgreSQL xmin).</summary>
    public uint Version { get; set; }

    /// <summary>Statuses that still occupy the customer's single subscription slot.</summary>
    public bool IsLive => Status is SubscriptionStatus.Active or SubscriptionStatus.Trialing
        or SubscriptionStatus.PastDue or SubscriptionStatus.Incomplete or SubscriptionStatus.Unpaid
        or SubscriptionStatus.Paused;

    /// <summary>Statuses that count towards recurring revenue.</summary>
    public bool CountsTowardsMrr => Status is SubscriptionStatus.Active or SubscriptionStatus.PastDue;
}

public class Invoice
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public Guid? SubscriptionId { get; set; }
    public Subscription? Subscription { get; set; }
    public required string StripeInvoiceId { get; set; }
    public string? Number { get; set; }
    public InvoiceStatus Status { get; set; }
    public long AmountDue { get; set; }
    public long AmountPaid { get; set; }
    public long Subtotal { get; set; }
    public long Total { get; set; }
    public string Currency { get; set; } = "usd";
    public string? BillingReason { get; set; }
    public DateTimeOffset PeriodStart { get; set; }
    public DateTimeOffset PeriodEnd { get; set; }
    public string? HostedInvoiceUrl { get; set; }
    public string? InvoicePdfUrl { get; set; }
    public string? StripePaymentIntentId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
    public List<InvoiceLine> Lines { get; set; } = [];
}

public class InvoiceLine
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid InvoiceId { get; set; }
    public string Description { get; set; } = "";
    public long Amount { get; set; }
    public long Quantity { get; set; } = 1;
}

public class Payment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public Guid? InvoiceId { get; set; }
    public Invoice? Invoice { get; set; }
    public required string StripePaymentIntentId { get; set; }
    public string? StripeChargeId { get; set; }
    public long Amount { get; set; }
    public long AmountRefunded { get; set; }
    public string Currency { get; set; } = "usd";
    public PaymentStatus Status { get; set; }
    public string? Description { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureMessage { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public List<Refund> Refunds { get; set; } = [];
}

public class Refund
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PaymentId { get; set; }
    public Payment Payment { get; set; } = null!;
    public required string StripeRefundId { get; set; }
    public long Amount { get; set; }
    public string? Reason { get; set; }
    public RefundStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Inbox row for a Stripe webhook. The unique Stripe event id is the dedup key.</summary>
public class WebhookEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string StripeEventId { get; set; }
    public required string Type { get; set; }
    public required string Payload { get; set; }
    public WebhookEventStatus Status { get; set; } = WebhookEventStatus.Pending;
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset StripeCreatedAt { get; set; }
    public DateTimeOffset ReceivedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }
}

public class IdempotencyKey
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>User + HTTP method + path, so keys cannot collide across callers or endpoints.</summary>
    public required string Scope { get; set; }
    public required string Key { get; set; }
    public required string RequestHash { get; set; }
    public int? ResponseStatus { get; set; }
    public string? ResponseBody { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public class AuditLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ActorUserId { get; set; }
    public required string Action { get; set; }
    public required string EntityType { get; set; }
    public required string EntityId { get; set; }
    public string? Details { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
