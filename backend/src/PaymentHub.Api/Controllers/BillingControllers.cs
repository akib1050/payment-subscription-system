using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PaymentHub.Api.Infrastructure;
using PaymentHub.Application;
using PaymentHub.Domain;
using PaymentHub.Infrastructure;

namespace PaymentHub.Api.Controllers;

public record PriceDto(Guid Id, long Amount, string Currency, BillingInterval Interval, bool Purchasable);
public record PlanDto(Guid Id, string Key, string Name, string Description, IReadOnlyList<string> Features, IReadOnlyList<PriceDto> Prices);
public record ConfigDto(string StripePublishableKey, int TrialDays, bool PaymentsEnabled);

[Route("api")]
public class CatalogController(IAppDbContext db, IPaymentGateway gateway, IOptions<StripeOptions> stripe, IOptions<BillingOptions> billing) : ApiController
{
    [HttpGet("plans")]
    public async Task<IReadOnlyList<PlanDto>> Plans(CancellationToken ct)
    {
        var plans = await db.Plans.AsNoTracking().Include(p => p.Prices).Where(p => p.IsActive).OrderBy(p => p.SortOrder).ToListAsync(ct);
        return plans.Select(p => new PlanDto(p.Id, p.Key, p.Name, p.Description, p.Features,
            p.Prices.OrderBy(x => x.Interval).Select(x => new PriceDto(x.Id, x.Amount, x.Currency, x.Interval, x.StripePriceId != null)).ToList())).ToList();
    }

    /// <summary>Public client configuration. The publishable key is safe to expose by design.</summary>
    [HttpGet("config")]
    public ConfigDto Config() => new(stripe.Value.PublishableKey, billing.Value.TrialDays, gateway.IsConfigured);
}

public record CheckoutRequest([Required] Guid PriceId, [MaxLength(64)] string? PromoCode);
public record ChangePlanRequest([Required] Guid PriceId);
public record SubscriptionDto(Guid Id, SubscriptionStatus Status, string PlanKey, string PlanName, Guid PriceId, long Amount, string Currency,
    BillingInterval Interval, DateTimeOffset CurrentPeriodStart, DateTimeOffset CurrentPeriodEnd, bool CancelAtPeriodEnd,
    DateTimeOffset? TrialEnd, DateTimeOffset? CanceledAt, string? DefaultPaymentMethodId)
{
    public static SubscriptionDto From(Subscription s) => new(s.Id, s.Status, s.Price.Plan.Key, s.Price.Plan.Name, s.PriceId, s.Price.Amount,
        s.Price.Currency, s.Price.Interval, s.CurrentPeriodStart, s.CurrentPeriodEnd, s.CancelAtPeriodEnd, s.TrialEnd, s.CanceledAt, s.DefaultPaymentMethodId);
}

[Authorize, Route("api")]
public class SubscriptionsController(SubscriptionService subscriptions) : ApiController
{
    /// <summary>Creates the subscription and returns the client secret the Payment Element confirms.</summary>
    [Idempotent, HttpPost("checkout/session")]
    public async Task<ActionResult<CheckoutResult>> Checkout(CheckoutRequest request, CancellationToken ct) =>
        await subscriptions.StartCheckoutAsync(UserId, request.PriceId, request.PromoCode, IdempotencyKey, ct);

    /// <summary>Returns 204 when the customer has no subscription.</summary>
    [HttpGet("subscriptions/me")]
    public async Task<ActionResult<SubscriptionDto>> Me(CancellationToken ct) =>
        await subscriptions.GetCurrentAsync(UserId, ct) is { } sub ? SubscriptionDto.From(sub) : NoContent();

    [HttpGet("subscriptions/me/proration-preview")]
    public async Task<ProrationPreview> Preview([FromQuery, Required] Guid priceId, CancellationToken ct) =>
        await subscriptions.PreviewChangeAsync(UserId, priceId, ct);

    [Idempotent, HttpPost("subscriptions/me/change-plan")]
    public async Task<ActionResult<SubscriptionDto>> ChangePlan(ChangePlanRequest request, CancellationToken ct) =>
        SubscriptionDto.From(await subscriptions.ChangePlanAsync(UserId, request.PriceId, IdempotencyKey, ct));

    [Idempotent, HttpPost("subscriptions/me/cancel")]
    public async Task<ActionResult<SubscriptionDto>> Cancel(CancellationToken ct) =>
        SubscriptionDto.From(await subscriptions.SetCancelAtPeriodEndAsync(UserId, true, IdempotencyKey, ct));

    [Idempotent, HttpPost("subscriptions/me/resume")]
    public async Task<ActionResult<SubscriptionDto>> Resume(CancellationToken ct) =>
        SubscriptionDto.From(await subscriptions.SetCancelAtPeriodEndAsync(UserId, false, IdempotencyKey, ct));
}

public record SetupIntentDto(string ClientSecret);

[Authorize, Route("api/payment-methods")]
public class PaymentMethodsController(IAppDbContext db, IPaymentGateway gateway, SubscriptionService subscriptions) : ApiController
{
    [HttpGet]
    public async Task<IReadOnlyList<PaymentMethodSummary>> List(CancellationToken ct)
    {
        var customerId = await CustomerIdAsync(ct);
        if (customerId is null) return [];
        var methods = await gateway.ListPaymentMethodsAsync(customerId, ct);
        // The first card is saved as the subscription's default rather than the customer's.
        var subscriptionDefault = (await subscriptions.GetCurrentAsync(UserId, ct))?.DefaultPaymentMethodId;
        var hasCustomerDefault = methods.Any(m => m.IsDefault);
        return methods.Select(m => m with { IsDefault = hasCustomerDefault ? m.IsDefault : m.Id == subscriptionDefault }).ToList();
    }

    /// <summary>Starts adding a new card; the browser confirms the returned secret with the Payment Element.</summary>
    [Idempotent, HttpPost("setup-intent")]
    public async Task<ActionResult<SetupIntentDto>> SetupIntent(CancellationToken ct) =>
        new SetupIntentDto(await gateway.CreateSetupIntentAsync(await RequireCustomerIdAsync(ct), $"setup:{UserId}:{IdempotencyKey}", ct));

    [HttpPost("{id}/default")]
    public async Task<IActionResult> SetDefault(string id, CancellationToken ct)
    {
        var sub = await subscriptions.GetCurrentAsync(UserId, ct);
        await gateway.SetDefaultPaymentMethodAsync(await RequireCustomerIdAsync(ct), id, sub?.StripeSubscriptionId, ct);
        if (sub is not null)
        {
            sub.DefaultPaymentMethodId = id;
            await db.SaveChangesAsync(ct);
        }
        return NoContent();
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Remove(string id, CancellationToken ct)
    {
        var sub = await subscriptions.GetCurrentAsync(UserId, ct);
        if (sub?.DefaultPaymentMethodId == id) throw AppException.Conflict("Choose another default card before removing this one.");
        await gateway.DetachPaymentMethodAsync(await RequireCustomerIdAsync(ct), id, ct);
        return NoContent();
    }

    private Task<string?> CustomerIdAsync(CancellationToken ct) =>
        db.Users.Where(u => u.Id == UserId).Select(u => u.StripeCustomerId).FirstOrDefaultAsync(ct);

    private async Task<string> RequireCustomerIdAsync(CancellationToken ct) =>
        await CustomerIdAsync(ct) ?? throw AppException.Conflict("Subscribe to a plan before managing payment methods.");
}

public record PaymentDto(Guid Id, DateTimeOffset CreatedAt, long Amount, long AmountRefunded, string Currency, PaymentStatus Status,
    string? Description, string? CardBrand, string? CardLast4, string? FailureMessage, string Type, Guid? InvoiceId, string? InvoiceNumber);
public record InvoiceLineDto(string Description, long Amount, long Quantity);
public record InvoiceDto(Guid Id, string? Number, InvoiceStatus Status, long AmountDue, long AmountPaid, long Subtotal, long Total, string Currency,
    DateTimeOffset PeriodStart, DateTimeOffset PeriodEnd, DateTimeOffset CreatedAt, DateTimeOffset? PaidAt,
    string? HostedInvoiceUrl, string? InvoicePdfUrl, IReadOnlyList<InvoiceLineDto> Lines);

public class PaymentQuery
{
    public PaymentStatus? Status { get; set; }
    /// <summary>"subscription" or "one-time".</summary>
    public string? Type { get; set; }
    public DateTimeOffset? From { get; set; }
    public DateTimeOffset? To { get; set; }
    public string? Search { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;

    public IQueryable<Payment> Apply(IQueryable<Payment> q)
    {
        if (Status is not null) q = q.Where(p => p.Status == Status);
        if (Type == "subscription") q = q.Where(p => p.InvoiceId != null);
        if (Type == "one-time") q = q.Where(p => p.InvoiceId == null);
        if (From is not null) q = q.Where(p => p.CreatedAt >= From);
        if (To is not null) q = q.Where(p => p.CreatedAt <= To);
        return q;
    }
}

[Authorize, Route("api")]
public class PaymentsController(IAppDbContext db) : ApiController
{
    [HttpGet("payments")]
    public async Task<Paged<PaymentDto>> List([FromQuery] PaymentQuery query, CancellationToken ct)
    {
        var (page, pageSize, skip) = Paged<PaymentDto>.Normalize(query.Page, query.PageSize);
        var q = query.Apply(Mine());
        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(p => p.CreatedAt).Skip(skip).Take(pageSize).Select(Projections.Payment).ToListAsync(ct);
        return new Paged<PaymentDto>(items, total, page, pageSize);
    }

    [HttpGet("payments/export")]
    public async Task<FileContentResult> Export([FromQuery] PaymentQuery query, CancellationToken ct)
    {
        var rows = await query.Apply(Mine()).OrderByDescending(p => p.CreatedAt).Take(5000).Select(Projections.Payment).ToListAsync(ct);
        return File(Csv.Payments(rows), "text/csv", $"payments-{DateTime.UtcNow:yyyyMMdd}.csv");
    }

    [HttpGet("invoices/{id:guid}")]
    public async Task<ActionResult<InvoiceDto>> Invoice(Guid id, CancellationToken ct)
    {
        var i = await db.Invoices.AsNoTracking().Include(x => x.Lines).FirstOrDefaultAsync(x => x.Id == id && x.UserId == UserId, ct);
        if (i is null) return NotFound();
        return new InvoiceDto(i.Id, i.Number, i.Status, i.AmountDue, i.AmountPaid, i.Subtotal, i.Total, i.Currency, i.PeriodStart, i.PeriodEnd,
            i.CreatedAt, i.PaidAt, i.HostedInvoiceUrl, i.InvoicePdfUrl, i.Lines.Select(l => new InvoiceLineDto(l.Description, l.Amount, l.Quantity)).ToList());
    }

    // Intents that were created but never attempted are noise in a customer's history.
    private IQueryable<Payment> Mine() => db.Payments.AsNoTracking().Where(p => p.UserId == UserId && p.Status != PaymentStatus.RequiresAction);
}

public static class Projections
{
    public static readonly System.Linq.Expressions.Expression<Func<Payment, PaymentDto>> Payment = p => new PaymentDto(
        p.Id, p.CreatedAt, p.Amount, p.AmountRefunded, p.Currency, p.Status, p.Description, p.CardBrand, p.CardLast4, p.FailureMessage,
        p.InvoiceId != null ? "subscription" : "one-time", p.InvoiceId, p.Invoice != null ? p.Invoice.Number : null);
}

public static class Csv
{
    public static byte[] Payments(IEnumerable<PaymentDto> rows, Func<PaymentDto, string>? customer = null)
    {
        var sb = new StringBuilder("Date,Amount,Refunded,Currency,Status,Type,Card,Invoice,Description");
        if (customer is not null) sb.Append(",Customer");
        sb.AppendLine();
        foreach (var p in rows)
        {
            sb.AppendJoin(',',
                p.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                (p.Amount / 100m).ToString("0.00", CultureInfo.InvariantCulture),
                (p.AmountRefunded / 100m).ToString("0.00", CultureInfo.InvariantCulture),
                p.Currency.ToUpperInvariant(), p.Status, p.Type,
                Escape(p.CardBrand is null ? "" : $"{p.CardBrand} {p.CardLast4}"), Escape(p.InvoiceNumber), Escape(p.Description));
            if (customer is not null) sb.Append(',').Append(Escape(customer(p)));
            sb.AppendLine();
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    /// <summary>Quotes a field and neutralises spreadsheet formula injection (=, +, -, @ prefixes).</summary>
    private static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value[0] is '=' or '+' or '-' or '@') value = "'" + value;
        return value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
    }
}
