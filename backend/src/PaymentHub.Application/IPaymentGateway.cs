using PaymentHub.Domain;

namespace PaymentHub.Application;

/// <summary>
/// The only seam to the payment provider. Everything above it works with the snapshot records
/// below, so another gateway can be added without touching application code.
/// Every mutating call takes an idempotency key that is forwarded to the provider.
/// </summary>
public interface IPaymentGateway
{
    bool IsConfigured { get; }

    bool VerifyWebhookSignature(string payload, string signatureHeader);

    Task<CatalogPrice> EnsurePriceAsync(EnsurePriceRequest request, CancellationToken ct);

    Task<string> CreateCustomerAsync(Guid userId, string email, string name, string idempotencyKey, CancellationToken ct);

    Task<CreateSubscriptionResult> CreateSubscriptionAsync(CreateSubscriptionRequest request, string idempotencyKey, CancellationToken ct);
    Task<SubscriptionSnapshot?> GetSubscriptionAsync(string subscriptionId, CancellationToken ct);
    Task<SubscriptionSnapshot> ChangePriceAsync(string subscriptionId, string newPriceId, string idempotencyKey, CancellationToken ct);
    Task<ProrationPreview> PreviewPriceChangeAsync(string customerId, string subscriptionId, string newPriceId, CancellationToken ct);
    Task<SubscriptionSnapshot> SetCancelAtPeriodEndAsync(string subscriptionId, bool cancel, string idempotencyKey, CancellationToken ct);
    Task<SubscriptionSnapshot> CancelNowAsync(string subscriptionId, string idempotencyKey, CancellationToken ct);

    Task<InvoiceSnapshot?> GetInvoiceAsync(string invoiceId, CancellationToken ct);
    Task<InvoiceSnapshot> PayInvoiceAsync(string invoiceId, string idempotencyKey, CancellationToken ct);

    Task<PaymentSnapshot?> GetPaymentAsync(string paymentIntentId, CancellationToken ct);
    Task<IReadOnlyList<RefundSnapshot>> ListRefundsAsync(string paymentIntentId, CancellationToken ct);
    Task<RefundSnapshot> RefundAsync(string paymentIntentId, long? amount, string? reason, string idempotencyKey, CancellationToken ct);

    Task<string> CreateSetupIntentAsync(string customerId, string idempotencyKey, CancellationToken ct);
    Task<IReadOnlyList<PaymentMethodSummary>> ListPaymentMethodsAsync(string customerId, CancellationToken ct);
    Task SetDefaultPaymentMethodAsync(string customerId, string paymentMethodId, string? subscriptionId, CancellationToken ct);
    Task DetachPaymentMethodAsync(string customerId, string paymentMethodId, CancellationToken ct);
}

public record EnsurePriceRequest(string PlanKey, string PlanName, string Description, string LookupKey,
    long Amount, string Currency, BillingInterval Interval);

public record CatalogPrice(string ProductId, string PriceId);

public record CreateSubscriptionRequest(string CustomerId, string PriceId, int TrialDays, string? PromoCode, Guid UserId);

/// <param name="ClientSecret">Secret the browser uses to confirm; null when nothing needs confirming.</param>
/// <param name="IntentType">"payment" or "setup" (trial with no amount due today).</param>
public record CreateSubscriptionResult(SubscriptionSnapshot Subscription, string? ClientSecret, string IntentType);

public record SubscriptionSnapshot(
    string Id, string CustomerId, string PriceId, SubscriptionStatus Status,
    DateTimeOffset CurrentPeriodStart, DateTimeOffset CurrentPeriodEnd, bool CancelAtPeriodEnd,
    DateTimeOffset? TrialEnd, DateTimeOffset? CanceledAt, DateTimeOffset? EndedAt,
    string? DefaultPaymentMethodId, string? LatestInvoiceId, DateTimeOffset Created);

public record InvoiceLineSnapshot(string Description, long Amount, long Quantity);

public record InvoiceSnapshot(
    string Id, string CustomerId, string? SubscriptionId, string? Number, InvoiceStatus Status,
    long AmountDue, long AmountPaid, long Subtotal, long Total, string Currency, string? BillingReason,
    DateTimeOffset PeriodStart, DateTimeOffset PeriodEnd, string? HostedInvoiceUrl, string? InvoicePdfUrl,
    string? PaymentIntentId, DateTimeOffset Created, DateTimeOffset? PaidAt,
    IReadOnlyList<InvoiceLineSnapshot> Lines);

public record PaymentSnapshot(
    string PaymentIntentId, string? CustomerId, string? ChargeId, long Amount, long AmountRefunded,
    string Currency, PaymentStatus Status, string? Description, string? CardBrand, string? CardLast4,
    string? FailureCode, string? FailureMessage, DateTimeOffset Created);

public record RefundSnapshot(string Id, string PaymentIntentId, long Amount, string? Reason, RefundStatus Status, DateTimeOffset Created);

public record PaymentMethodSummary(string Id, string Brand, string Last4, long ExpMonth, long ExpYear, bool IsDefault);

public record ProrationPreview(long AmountDueNow, long NewRecurringAmount, string Currency,
    DateTimeOffset? NextChargeAt, IReadOnlyList<InvoiceLineSnapshot> Lines);
