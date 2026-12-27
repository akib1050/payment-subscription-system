using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PaymentHub.Application;
using PaymentHub.Domain;
using PaymentHub.Infrastructure;

namespace PaymentHub.Tests;

public class DemoSeederTests
{
    [Fact]
    public async Task Demo_data_populates_the_dashboard_and_is_only_seeded_once()
    {
        using var test = new TestDb();
        await using var db = test.NewContext();
        var seeder = new DemoSeeder(db, NullLogger<DemoSeeder>.Instance);

        await seeder.SeedAsync();
        var customers = await db.Users.CountAsync(u => u.Email.EndsWith(DemoSeeder.EmailDomain));
        var payments = await db.Payments.CountAsync();
        await seeder.SeedAsync();

        Assert.Equal(40, customers);
        Assert.Equal(customers, await db.Users.CountAsync(u => u.Email.EndsWith(DemoSeeder.EmailDomain)));
        Assert.Equal(payments, await db.Payments.CountAsync());

        var statuses = await db.Subscriptions.Select(s => s.Status).Distinct().ToListAsync();
        Assert.Contains(SubscriptionStatus.Active, statuses);
        Assert.Contains(SubscriptionStatus.Trialing, statuses);
        Assert.Contains(SubscriptionStatus.PastDue, statuses);
        Assert.Contains(SubscriptionStatus.Canceled, statuses);
        Assert.Contains(await db.WebhookEvents.Select(e => e.Status).Distinct().ToListAsync(), s => s == WebhookEventStatus.DeadLetter);

        var metrics = await new MetricsService(db).GetAsync(30, default);
        Assert.True(metrics.Mrr.Value > 0);
        Assert.True(metrics.NetRevenue.Value > 0);
        Assert.True(metrics.ActiveTrials.Value > 0);
        Assert.True(metrics.FailedPayments.Value > 0);
    }
}
