using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using PaymentHub.Application;
using PaymentHub.Domain;

namespace PaymentHub.Infrastructure;

public static class Setup
{
    public static IServiceCollection AddPaymentHub(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<StripeOptions>(config.GetSection(StripeOptions.Section));
        services.Configure<BillingOptions>(config.GetSection(BillingOptions.Section));

        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(ResolveConnectionString(config)));
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());

        services.AddSingleton<IPaymentGateway, StripePaymentGateway>();
        services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();

        services.AddScoped<BillingSync>();
        services.AddScoped<WebhookInbox>();
        services.AddScoped<WebhookProcessor>();
        services.AddScoped<SubscriptionService>();
        services.AddScoped<AdminService>();
        services.AddScoped<MetricsService>();
        services.AddScoped<DbInitializer>();
        services.AddScoped<DemoSeeder>();

        services.AddHostedService<WebhookWorker>();
        services.AddHostedService<IdempotencyCleanupWorker>();
        return services;
    }

    /// <summary>
    /// Hosts such as Render hand out the database as a DATABASE_URL (postgresql://user:pass@host:port/db),
    /// which Npgsql does not accept. When it is set it wins over ConnectionStrings:Default.
    /// </summary>
    public static string? ResolveConnectionString(IConfiguration config)
    {
        var url = config["DATABASE_URL"];
        if (string.IsNullOrWhiteSpace(url)) return config.GetConnectionString("Default");

        var uri = new Uri(url);
        var userInfo = uri.UserInfo.Split(':', 2);
        return new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 5432,
            Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')),
            Username = Uri.UnescapeDataString(userInfo[0]),
            Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : null,
        }.ConnectionString;
    }
}

/// <summary>Applies migrations, seeds the plan catalog and admin user, and syncs prices to Stripe.</summary>
public class DbInitializer(AppDbContext db, IPaymentGateway gateway, IPasswordHasher<User> hasher, IConfiguration config, DemoSeeder demo, ILogger<DbInitializer> log)
{
    private static readonly (string Key, string Name, string Description, long Monthly, long Yearly, string[] Features)[] Catalog =
    [
        ("starter", "Starter", "For individuals getting started.", 1900, 19000,
            ["5 projects", "10k API calls / month", "Email support", "Basic analytics"]),
        ("pro", "Pro", "For growing teams.", 4900, 49000,
            ["Unlimited projects", "500k API calls / month", "Priority support", "Advanced analytics", "Custom domain"]),
        ("enterprise", "Enterprise", "For organisations with advanced needs.", 19900, 199000,
            ["Unlimited everything", "SLA guarantee", "Dedicated support", "SSO & SAML", "Audit logs"]),
    ];

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await db.Database.MigrateAsync(ct);
        await SeedPlansAsync(ct);
        await SeedAdminAsync(ct);
        await SyncCatalogAsync(ct);
        if (string.Equals(config["Demo:SeedData"], "true", StringComparison.OrdinalIgnoreCase)) await demo.SeedAsync(ct);
    }

    private async Task SeedPlansAsync(CancellationToken ct)
    {
        if (await db.Plans.AnyAsync(ct)) return;
        var order = 0;
        foreach (var p in Catalog)
        {
            db.Plans.Add(new Plan
            {
                Key = p.Key, Name = p.Name, Description = p.Description, Features = [.. p.Features], SortOrder = order++,
                Prices =
                [
                    new Price { Amount = p.Monthly, Interval = BillingInterval.Month, LookupKey = $"{p.Key}_monthly" },
                    new Price { Amount = p.Yearly, Interval = BillingInterval.Year, LookupKey = $"{p.Key}_yearly" },
                ],
            });
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task SeedAdminAsync(CancellationToken ct)
    {
        var email = config["Admin:Email"]?.Trim().ToLowerInvariant();
        var password = config["Admin:Password"];
        if (string.IsNullOrWhiteSpace(email)) return;

        // An account that already registered with this email is promoted and keeps its own password.
        if (await db.Users.FirstOrDefaultAsync(u => u.Email == email, ct) is { } existing)
        {
            if (existing.Role == UserRole.Admin) return;
            existing.Role = UserRole.Admin;
            await db.SaveChangesAsync(ct);
            log.LogInformation("Promoted existing user {Email} to admin", email);
            return;
        }
        if (string.IsNullOrWhiteSpace(password)) return;

        var admin = new User { Email = email, FullName = "Admin", Role = UserRole.Admin };
        admin.PasswordHash = hasher.HashPassword(admin, password);
        db.Users.Add(admin);
        await db.SaveChangesAsync(ct);
        log.LogInformation("Seeded admin user {Email}", email);
    }

    private async Task SyncCatalogAsync(CancellationToken ct)
    {
        if (!gateway.IsConfigured)
        {
            log.LogWarning("Stripe is not configured; plans are visible but cannot be purchased. Set Stripe:SecretKey.");
            return;
        }

        try
        {
            foreach (var price in await db.Prices.Include(p => p.Plan).Where(p => p.StripePriceId == null).ToListAsync(ct))
            {
                var result = await gateway.EnsurePriceAsync(new EnsurePriceRequest(price.Plan.Key, price.Plan.Name, price.Plan.Description,
                    price.LookupKey, price.Amount, price.Currency, price.Interval), ct);
                price.StripePriceId = result.PriceId;
                price.Plan.StripeProductId = result.ProductId;
                await db.SaveChangesAsync(ct);
                log.LogInformation("Synced price {LookupKey} -> {StripePriceId}", price.LookupKey, result.PriceId);
            }
        }
        catch (AppException ex)
        {
            // A bad key should not stop the API from starting; purchases stay disabled until it is fixed.
            log.LogError(ex, "Could not sync the plan catalog to Stripe");
        }
    }
}
