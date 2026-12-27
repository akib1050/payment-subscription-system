using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using PaymentHub.Application;
using PaymentHub.Domain;
using PaymentHub.Infrastructure;

namespace PaymentHub.Tests;

/// <summary>Boots the real API pipeline against a throwaway SQLite file and the fake gateway.</summary>
public class ApiFactory : WebApplicationFactory<Program>
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"paymenthub-test-{Guid.NewGuid():N}.db");
    public FakeGateway Gateway { get; } = new();
    public Guid MonthlyPriceId { get; private set; }
    public Guid YearlyPriceId { get; private set; }

    static ApiFactory()
    {
        // Program reads configuration before the factory's overrides apply, so these go in as environment variables.
        Environment.SetEnvironmentVariable("Jwt__Key", "test-signing-key-0123456789-0123456789-abcdef");
        Environment.SetEnvironmentVariable("Billing__TrialDays", "0");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<AppDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>();
            services.AddDbContext<AppDbContext>(o => o.UseSqlite($"DataSource={_dbPath}"));

            services.RemoveAll<IPaymentGateway>();
            services.AddSingleton<IPaymentGateway>(Gateway);

            // Background workers are removed so tests drive processing deterministically.
            foreach (var worker in services.Where(d => d.ServiceType == typeof(IHostedService)
                         && d.ImplementationType?.Namespace == typeof(WebhookWorker).Namespace).ToList())
                services.Remove(worker);
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        var plan = new Plan { Key = "pro", Name = "Pro" };
        var monthly = new Price { Plan = plan, Amount = 4900, Interval = BillingInterval.Month, LookupKey = "pro_monthly", StripePriceId = "price_pro_monthly" };
        var yearly = new Price { Plan = plan, Amount = 49000, Interval = BillingInterval.Year, LookupKey = "pro_yearly", StripePriceId = "price_pro_yearly" };
        db.AddRange(plan, monthly, yearly);
        db.SaveChanges();
        (MonthlyPriceId, YearlyPriceId) = (monthly.Id, yearly.Id);
        return host;
    }

    public async Task<HttpClient> SignedInClientAsync()
    {
        var client = CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/register",
            new { email = $"{Guid.NewGuid():N}@example.com", password = "Password123!", fullName = "Test User" });
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }
}

public class ApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static HttpRequestMessage Checkout(Guid priceId, string? key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/checkout/session") { Content = JsonContent.Create(new { priceId }) };
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        return request;
    }

    [Fact]
    public async Task Mutating_endpoints_require_an_idempotency_key()
    {
        var client = await factory.SignedInClientAsync();
        var response = await client.SendAsync(Checkout(factory.MonthlyPriceId, key: null));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Retry_with_the_same_key_replays_the_original_response()
    {
        var client = await factory.SignedInClientAsync();
        var before = factory.Gateway.SubscriptionsCreated;

        var first = await client.SendAsync(Checkout(factory.MonthlyPriceId, "key-replay"));
        var second = await client.SendAsync(Checkout(factory.MonthlyPriceId, "key-replay"));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.False(first.Headers.Contains("Idempotent-Replayed"));
        Assert.True(second.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        Assert.Equal(before + 1, factory.Gateway.SubscriptionsCreated);
    }

    [Fact]
    public async Task Same_key_with_a_different_body_is_rejected()
    {
        var client = await factory.SignedInClientAsync();
        var before = factory.Gateway.SubscriptionsCreated;

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Checkout(factory.MonthlyPriceId, "key-conflict"))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.SendAsync(Checkout(factory.YearlyPriceId, "key-conflict"))).StatusCode);
        Assert.Equal(before + 1, factory.Gateway.SubscriptionsCreated);
    }

    [Fact]
    public async Task Keys_are_scoped_to_the_caller()
    {
        var alice = await factory.SignedInClientAsync();
        var bob = await factory.SignedInClientAsync();

        var a = await alice.SendAsync(Checkout(factory.MonthlyPriceId, "shared-key"));
        var b = await bob.SendAsync(Checkout(factory.MonthlyPriceId, "shared-key"));

        Assert.False(b.Headers.Contains("Idempotent-Replayed"));
        Assert.NotEqual(await a.Content.ReadAsStringAsync(), await b.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Concurrent_requests_with_one_key_execute_once()
    {
        var client = await factory.SignedInClientAsync();
        var before = factory.Gateway.SubscriptionsCreated;
        factory.Gateway.CreateDelay = TimeSpan.FromMilliseconds(300);
        try
        {
            var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.SendAsync(Checkout(factory.MonthlyPriceId, "key-race"))));

            // Exactly one request runs; the rest are told it is in progress, or get its stored response.
            Assert.Equal(before + 1, factory.Gateway.SubscriptionsCreated);
            Assert.All(responses, r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }));
            Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK && !r.Headers.Contains("Idempotent-Replayed")));
        }
        finally
        {
            factory.Gateway.CreateDelay = TimeSpan.Zero;
        }
    }

    [Fact]
    public async Task A_failed_request_releases_its_key_so_it_can_be_retried()
    {
        var client = await factory.SignedInClientAsync();
        var missing = await client.SendAsync(Checkout(Guid.NewGuid(), "key-retry"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        // The key is free again: a corrected request may reuse it (no 422) and it really executes (no replay).
        var corrected = await client.SendAsync(Checkout(factory.MonthlyPriceId, "key-retry"));
        Assert.Equal(HttpStatusCode.OK, corrected.StatusCode);
        Assert.False(corrected.Headers.Contains("Idempotent-Replayed"));
    }

    [Fact]
    public async Task Webhook_with_an_invalid_signature_is_rejected()
    {
        var response = await PostWebhookAsync(TestDb.Event("evt_bad", "invoice.paid", """{"id":"in_1"}"""), "forged");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        using var scope = factory.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<AppDbContext>().WebhookEvents.AnyAsync(e => e.StripeEventId == "evt_bad"));
    }

    [Fact]
    public async Task Webhook_redelivery_is_acknowledged_but_stored_once()
    {
        var payload = TestDb.Event("evt_twice", "customer.created", """{"id":"cus_1"}""");

        var first = await (await PostWebhookAsync(payload, "valid")).Content.ReadFromJsonAsync<JsonElement>();
        var second = await (await PostWebhookAsync(payload, "valid")).Content.ReadFromJsonAsync<JsonElement>();

        Assert.False(first.GetProperty("duplicate").GetBoolean());
        Assert.True(second.GetProperty("duplicate").GetBoolean());
        using var scope = factory.Services.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<AppDbContext>().WebhookEvents.CountAsync(e => e.StripeEventId == "evt_twice"));
    }

    [Fact]
    public async Task Checkout_then_webhook_activates_the_subscription_end_to_end()
    {
        var client = await factory.SignedInClientAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync("/api/subscriptions/me")).StatusCode);

        var checkout = await (await client.SendAsync(Checkout(factory.MonthlyPriceId, "key-e2e"))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("payment", checkout.GetProperty("intentType").GetString());

        // The customer pays in the browser; Stripe then tells us through a webhook.
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stripeId = (await db.Subscriptions.SingleAsync(s => s.Id == checkout.GetProperty("subscriptionId").GetGuid())).StripeSubscriptionId;
        factory.Gateway.Subscriptions[stripeId] = factory.Gateway.Subscriptions[stripeId] with { Status = SubscriptionStatus.Active };
        await PostWebhookAsync(TestDb.Event("evt_e2e", "customer.subscription.updated", $$"""{"id":"{{stripeId}}"}"""), "valid");
        await scope.ServiceProvider.GetRequiredService<WebhookProcessor>().ProcessDueAsync(default);

        var me = await client.GetFromJsonAsync<JsonElement>("/api/subscriptions/me");
        Assert.Equal("Active", me.GetProperty("status").GetString());
        Assert.Equal("pro", me.GetProperty("planKey").GetString());
    }

    [Fact]
    public async Task Admin_endpoints_are_forbidden_to_customers()
    {
        var client = await factory.SignedInClientAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/admin/metrics")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync("/api/subscriptions/me")).StatusCode);
    }

    [Fact]
    public async Task A_role_change_applies_to_tokens_issued_before_it()
    {
        var client = await factory.SignedInClientAsync();
        var userId = (await client.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/admin/metrics")).StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users.SingleAsync(u => u.Id == userId);

        user.Role = UserRole.Admin;
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/admin/metrics")).StatusCode);

        user.Role = UserRole.Customer;
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/admin/metrics")).StatusCode);

        db.Users.Remove(user);
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscriptions/me")).StatusCode);
    }

    private Task<HttpResponseMessage> PostWebhookAsync(string payload, string signature)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/stripe") { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        request.Headers.Add("Stripe-Signature", signature);
        return factory.CreateClient().SendAsync(request);
    }
}
