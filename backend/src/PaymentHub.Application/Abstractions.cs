using Microsoft.EntityFrameworkCore;
using PaymentHub.Domain;

namespace PaymentHub.Application;

public interface IAppDbContext
{
    DbSet<User> Users { get; }
    DbSet<Plan> Plans { get; }
    DbSet<Price> Prices { get; }
    DbSet<Subscription> Subscriptions { get; }
    DbSet<Invoice> Invoices { get; }
    DbSet<InvoiceLine> InvoiceLines { get; }
    DbSet<Payment> Payments { get; }
    DbSet<Refund> Refunds { get; }
    DbSet<WebhookEvent> WebhookEvents { get; }
    DbSet<IdempotencyKey> IdempotencyKeys { get; }
    DbSet<AuditLog> AuditLogs { get; }

    Task<int> SaveChangesAsync(CancellationToken ct = default);

    /// <summary>Drops all tracked state, e.g. after a failed save, so the context can be reused.</summary>
    void ClearTracking();
}

/// <summary>An expected, client-facing failure. Mapped to an RFC 7807 problem response.</summary>
public class AppException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;

    public static AppException NotFound(string message) => new(404, message);
    public static AppException Conflict(string message) => new(409, message);
    public static AppException BadRequest(string message) => new(400, message);
}

public class BillingOptions
{
    public const string Section = "Billing";
    public int TrialDays { get; set; }
    public int WebhookMaxAttempts { get; set; } = 5;
    public int WebhookPollSeconds { get; set; } = 2;
    public int IdempotencyKeyHours { get; set; } = 24;
}
