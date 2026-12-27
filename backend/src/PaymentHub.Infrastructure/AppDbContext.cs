using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using PaymentHub.Application;
using PaymentHub.Domain;

namespace PaymentHub.Infrastructure;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options), IAppDbContext
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Plan> Plans => Set<Plan>();
    public DbSet<Price> Prices => Set<Price>();
    public DbSet<Subscription> Subscriptions => Set<Subscription>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<InvoiceLine> InvoiceLines => Set<InvoiceLine>();
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<Refund> Refunds => Set<Refund>();
    public DbSet<WebhookEvent> WebhookEvents => Set<WebhookEvent>();
    public DbSet<IdempotencyKey> IdempotencyKeys => Set<IdempotencyKey>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    public void ClearTracking() => ChangeTracker.Clear();

    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        // Enums are stored as text so rows stay readable and reordering an enum cannot corrupt data.
        builder.Properties<UserRole>().HaveConversion<string>().HaveMaxLength(32);
        builder.Properties<BillingInterval>().HaveConversion<string>().HaveMaxLength(32);
        builder.Properties<SubscriptionStatus>().HaveConversion<string>().HaveMaxLength(32);
        builder.Properties<InvoiceStatus>().HaveConversion<string>().HaveMaxLength(32);
        builder.Properties<PaymentStatus>().HaveConversion<string>().HaveMaxLength(32);
        builder.Properties<RefundStatus>().HaveConversion<string>().HaveMaxLength(32);
        builder.Properties<WebhookEventStatus>().HaveConversion<string>().HaveMaxLength(32);

        // SQLite (used by the test suite) cannot compare DateTimeOffset natively.
        if (Database.ProviderName?.Contains("Sqlite") == true)
            builder.Properties<DateTimeOffset>().HaveConversion<DateTimeOffsetToBinaryConverter>();
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<User>(e =>
        {
            e.ToTable("users");
            e.HasIndex(x => x.Email).IsUnique();
            e.HasIndex(x => x.StripeCustomerId).IsUnique();
            e.Property(x => x.Email).HasMaxLength(320);
        });

        b.Entity<Plan>(e =>
        {
            e.ToTable("plans");
            e.HasIndex(x => x.Key).IsUnique();
        });

        b.Entity<Price>(e =>
        {
            e.ToTable("prices");
            e.HasIndex(x => x.LookupKey).IsUnique();
            e.HasIndex(x => x.StripePriceId).IsUnique();
            e.HasOne(x => x.Plan).WithMany(p => p.Prices).HasForeignKey(x => x.PlanId);
            e.Ignore(x => x.MonthlyAmount);
        });

        b.Entity<Subscription>(e =>
        {
            e.ToTable("subscriptions");
            e.HasIndex(x => x.StripeSubscriptionId).IsUnique();
            e.HasIndex(x => x.UserId);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId);
            e.HasOne(x => x.Price).WithMany().HasForeignKey(x => x.PriceId);
            e.Ignore(x => x.IsLive);
            e.Ignore(x => x.CountsTowardsMrr);
            if (Database.IsNpgsql()) e.Property(x => x.Version).IsRowVersion();
            else e.Ignore(x => x.Version);
        });

        b.Entity<Invoice>(e =>
        {
            e.ToTable("invoices");
            e.HasIndex(x => x.StripeInvoiceId).IsUnique();
            e.HasIndex(x => x.StripePaymentIntentId);
            e.HasIndex(x => x.UserId);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId);
            e.HasOne(x => x.Subscription).WithMany().HasForeignKey(x => x.SubscriptionId);
            e.HasMany(x => x.Lines).WithOne().HasForeignKey(x => x.InvoiceId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<InvoiceLine>().ToTable("invoice_lines");

        b.Entity<Payment>(e =>
        {
            e.ToTable("payments");
            e.HasIndex(x => x.StripePaymentIntentId).IsUnique();
            e.HasIndex(x => new { x.UserId, x.CreatedAt });
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId);
            e.HasOne(x => x.Invoice).WithMany().HasForeignKey(x => x.InvoiceId);
        });

        b.Entity<Refund>(e =>
        {
            e.ToTable("refunds");
            e.HasIndex(x => x.StripeRefundId).IsUnique();
            e.HasOne(x => x.Payment).WithMany(p => p.Refunds).HasForeignKey(x => x.PaymentId);
        });

        b.Entity<WebhookEvent>(e =>
        {
            e.ToTable("webhook_events");
            e.HasIndex(x => x.StripeEventId).IsUnique();   // the dedup guarantee
            e.HasIndex(x => new { x.Status, x.NextAttemptAt });
        });

        b.Entity<IdempotencyKey>(e =>
        {
            e.ToTable("idempotency_keys");
            e.HasIndex(x => new { x.Scope, x.Key }).IsUnique();   // exactly one execution per key
            e.HasIndex(x => x.ExpiresAt);
            e.Property(x => x.Key).HasMaxLength(255);
        });

        b.Entity<AuditLog>(e =>
        {
            e.ToTable("audit_logs");
            e.HasIndex(x => x.CreatedAt);
        });
    }
}
