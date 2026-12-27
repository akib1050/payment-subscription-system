using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PaymentHub.Api.Infrastructure;
using PaymentHub.Application;
using PaymentHub.Domain;

namespace PaymentHub.Api.Controllers;

public record SubscriberDto(Guid SubscriptionId, Guid UserId, string CustomerName, string CustomerEmail, string PlanKey, string PlanName,
    long Amount, string Currency, BillingInterval Interval, SubscriptionStatus Status, string? CardBrand, string? CardLast4,
    DateTimeOffset? NextInvoiceOn, DateTimeOffset StartedAt, DateTimeOffset CurrentPeriodEnd, bool CancelAtPeriodEnd);
public record AdminPaymentDto(PaymentDto Payment, Guid UserId, string CustomerName, string CustomerEmail, string StripePaymentIntentId);
public record RefundRequest([Range(1, long.MaxValue)] long? Amount, [MaxLength(200)] string? Reason);
public record CancelRequest(bool Immediately);
public record WebhookEventDto(Guid Id, string StripeEventId, string Type, WebhookEventStatus Status, int Attempts, string? LastError,
    DateTimeOffset StripeCreatedAt, DateTimeOffset ReceivedAt, DateTimeOffset? ProcessedAt, DateTimeOffset? NextAttemptAt);
public record WebhookEventDetailDto(WebhookEventDto Event, string Payload);
public record AuditLogDto(Guid Id, DateTimeOffset CreatedAt, string Actor, string Action, string EntityType, string EntityId, string? Details);

[Authorize(Roles = nameof(UserRole.Admin)), Route("api/admin")]
public class AdminController(IAppDbContext db, AdminService admin, MetricsService metrics, WebhookProcessor webhooks) : ApiController
{
    [HttpGet("metrics")]
    public Task<DashboardMetrics> Metrics([FromQuery] int rangeDays = 30, CancellationToken ct = default) => metrics.GetAsync(rangeDays, ct);

    [HttpGet("subscribers")]
    public async Task<Paged<SubscriberDto>> Subscribers([FromQuery] string? search, [FromQuery] string? plan, [FromQuery] SubscriptionStatus? status,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        (page, pageSize, var skip) = Paged<SubscriberDto>.Normalize(page, pageSize);
        var q = db.Subscriptions.AsNoTracking().Where(s => s.Status != SubscriptionStatus.Incomplete && s.Status != SubscriptionStatus.IncompleteExpired);
        if (status is not null) q = q.Where(s => s.Status == status);
        if (!string.IsNullOrWhiteSpace(plan)) q = q.Where(s => s.Price.Plan.Key == plan);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            q = q.Where(s => s.User.Email.ToLower().Contains(term) || s.User.FullName.ToLower().Contains(term));
        }

        var total = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(s => s.CreatedAt).Skip(skip).Take(pageSize)
            .Select(s => new
            {
                Sub = s, s.User, s.Price, Plan = s.Price.Plan,
                Card = db.Payments.Where(p => p.UserId == s.UserId && p.CardLast4 != null)
                    .OrderByDescending(p => p.CreatedAt).Select(p => new { p.CardBrand, p.CardLast4 }).FirstOrDefault(),
            }).ToListAsync(ct);

        var items = rows.Select(r => new SubscriberDto(r.Sub.Id, r.User.Id, r.User.FullName, r.User.Email, r.Plan.Key, r.Plan.Name,
            r.Price.Amount, r.Price.Currency, r.Price.Interval, r.Sub.Status, r.Card?.CardBrand, r.Card?.CardLast4,
            r.Sub.CancelAtPeriodEnd || !r.Sub.IsLive ? null : r.Sub.CurrentPeriodEnd, r.Sub.CreatedAt, r.Sub.CurrentPeriodEnd, r.Sub.CancelAtPeriodEnd)).ToList();
        return new Paged<SubscriberDto>(items, total, page, pageSize);
    }

    [HttpGet("payments")]
    public async Task<Paged<AdminPaymentDto>> Payments([FromQuery] PaymentQuery query, CancellationToken ct)
    {
        var (page, pageSize, skip) = Paged<AdminPaymentDto>.Normalize(query.Page, query.PageSize);
        var q = FilterPayments(query);
        var total = await q.CountAsync(ct);
        var payments = await q.OrderByDescending(p => p.CreatedAt).Skip(skip).Take(pageSize).Include(p => p.User).Include(p => p.Invoice).ToListAsync(ct);
        return new Paged<AdminPaymentDto>(payments.Select(ToAdminDto).ToList(), total, page, pageSize);
    }

    [HttpGet("payments/export")]
    public async Task<FileContentResult> ExportPayments([FromQuery] PaymentQuery query, CancellationToken ct)
    {
        var payments = await FilterPayments(query).OrderByDescending(p => p.CreatedAt).Take(10000).Include(p => p.User).Include(p => p.Invoice).ToListAsync(ct);
        var rows = payments.Select(ToAdminDto).ToList();
        var emails = rows.ToDictionary(r => r.Payment.Id, r => r.CustomerEmail);
        return File(Csv.Payments(rows.Select(r => r.Payment), p => emails[p.Id]), "text/csv", $"payments-{DateTime.UtcNow:yyyyMMdd}.csv");
    }

    [Idempotent, HttpPost("payments/{id:guid}/refund")]
    public async Task<ActionResult<AdminPaymentDto>> Refund(Guid id, RefundRequest request, CancellationToken ct)
    {
        var payment = await admin.RefundAsync(UserId, id, request.Amount, request.Reason, IdempotencyKey, ct);
        return await LoadPaymentAsync(payment.Id, ct);
    }

    [Idempotent, HttpPost("subscriptions/{id:guid}/cancel")]
    public async Task<IActionResult> CancelSubscription(Guid id, CancelRequest request, CancellationToken ct)
    {
        var sub = await admin.CancelSubscriptionAsync(UserId, id, request.Immediately, IdempotencyKey, ct);
        return Ok(new { sub.Id, sub.Status, sub.CancelAtPeriodEnd });
    }

    [Idempotent, HttpPost("invoices/{id:guid}/retry")]
    public async Task<IActionResult> RetryInvoice(Guid id, CancellationToken ct)
    {
        var invoice = await admin.RetryInvoiceAsync(UserId, id, IdempotencyKey, ct);
        return Ok(new { invoice.Id, invoice.Status, invoice.AmountPaid });
    }

    [HttpGet("webhooks")]
    public async Task<Paged<WebhookEventDto>> Webhooks([FromQuery] WebhookEventStatus? status, [FromQuery] string? type,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 25, CancellationToken ct = default)
    {
        (page, pageSize, var skip) = Paged<WebhookEventDto>.Normalize(page, pageSize);
        var q = db.WebhookEvents.AsNoTracking();
        if (status is not null) q = q.Where(e => e.Status == status);
        if (!string.IsNullOrWhiteSpace(type)) q = q.Where(e => e.Type.StartsWith(type));
        var total = await q.CountAsync(ct);
        var events = await q.OrderByDescending(e => e.ReceivedAt).Skip(skip).Take(pageSize).ToListAsync(ct);
        return new Paged<WebhookEventDto>(events.Select(ToDto).ToList(), total, page, pageSize);
    }

    [HttpGet("webhooks/{id:guid}")]
    public async Task<ActionResult<WebhookEventDetailDto>> Webhook(Guid id, CancellationToken ct) =>
        await db.WebhookEvents.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct) is { } e ? new WebhookEventDetailDto(ToDto(e), e.Payload) : NotFound();

    /// <summary>Re-queues an event. Handlers are idempotent, so replaying a processed event is safe.</summary>
    [HttpPost("webhooks/{id:guid}/replay")]
    public async Task<IActionResult> Replay(Guid id, CancellationToken ct)
    {
        if (!await webhooks.RequeueAsync(id, ct)) throw AppException.Conflict("Event not found or currently being processed.");
        db.AuditLogs.Add(new AuditLog { ActorUserId = UserId, Action = "webhook.replay", EntityType = nameof(WebhookEvent), EntityId = id.ToString() });
        await db.SaveChangesAsync(ct);
        return Accepted();
    }

    [HttpGet("audit-logs")]
    public async Task<Paged<AuditLogDto>> AuditLogs([FromQuery] int page = 1, [FromQuery] int pageSize = 25, CancellationToken ct = default)
    {
        (page, pageSize, var skip) = Paged<AuditLogDto>.Normalize(page, pageSize);
        var total = await db.AuditLogs.CountAsync(ct);
        var items = await db.AuditLogs.AsNoTracking().OrderByDescending(a => a.CreatedAt).Skip(skip).Take(pageSize)
            .Select(a => new AuditLogDto(a.Id, a.CreatedAt, db.Users.Where(u => u.Id == a.ActorUserId).Select(u => u.Email).FirstOrDefault() ?? "unknown",
                a.Action, a.EntityType, a.EntityId, a.Details)).ToListAsync(ct);
        return new Paged<AuditLogDto>(items, total, page, pageSize);
    }

    private IQueryable<Payment> FilterPayments(PaymentQuery query)
    {
        var q = query.Apply(db.Payments.AsNoTracking());
        if (string.IsNullOrWhiteSpace(query.Search)) return q;
        var term = query.Search.Trim().ToLower();
        return q.Where(p => p.User.Email.ToLower().Contains(term) || p.User.FullName.ToLower().Contains(term) || p.StripePaymentIntentId.ToLower().Contains(term));
    }

    private async Task<AdminPaymentDto> LoadPaymentAsync(Guid id, CancellationToken ct) =>
        ToAdminDto(await db.Payments.AsNoTracking().Include(p => p.User).Include(p => p.Invoice).FirstAsync(p => p.Id == id, ct));

    private static AdminPaymentDto ToAdminDto(Payment p) => new(
        new PaymentDto(p.Id, p.CreatedAt, p.Amount, p.AmountRefunded, p.Currency, p.Status, p.Description, p.CardBrand, p.CardLast4, p.FailureMessage,
            p.InvoiceId != null ? "subscription" : "one-time", p.InvoiceId, p.Invoice?.Number),
        p.UserId, p.User.FullName, p.User.Email, p.StripePaymentIntentId);

    private static WebhookEventDto ToDto(WebhookEvent e) => new(e.Id, e.StripeEventId, e.Type, e.Status, e.Attempts, e.LastError,
        e.StripeCreatedAt, e.ReceivedAt, e.ProcessedAt, e.NextAttemptAt);
}
