using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PaymentHub.Domain;

namespace PaymentHub.Application;

public enum InboxResult { Accepted, Duplicate }

/// <summary>
/// Inbox pattern: the HTTP endpoint only verifies and stores the event, then returns 200.
/// The unique index on the Stripe event id makes redelivery a no-op.
/// </summary>
public class WebhookInbox(IAppDbContext db)
{
    public async Task<InboxResult> ReceiveAsync(string payload, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        var evt = new WebhookEvent
        {
            StripeEventId = root.GetProperty("id").GetString()!,
            Type = root.GetProperty("type").GetString()!,
            Payload = payload,
            StripeCreatedAt = DateTimeOffset.FromUnixTimeSeconds(root.GetProperty("created").GetInt64()),
        };

        if (await db.WebhookEvents.AnyAsync(e => e.StripeEventId == evt.StripeEventId, ct)) return InboxResult.Duplicate;

        db.WebhookEvents.Add(evt);
        try
        {
            await db.SaveChangesAsync(ct);
            return InboxResult.Accepted;
        }
        catch (DbUpdateException)
        {
            // Two deliveries raced past the check above; the unique index let exactly one through.
            db.ClearTracking();
            if (await db.WebhookEvents.AnyAsync(e => e.StripeEventId == evt.StripeEventId, ct)) return InboxResult.Duplicate;
            throw;
        }
    }
}

public class WebhookProcessor(IAppDbContext db, BillingSync sync, IOptions<BillingOptions> options, ILogger<WebhookProcessor> log)
{
    /// <summary>How long a claimed event may sit in Processing before another worker may take it over.</summary>
    private static readonly TimeSpan ClaimTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Processes every due event, oldest first. Returns how many were attempted.</summary>
    public async Task<int> ProcessDueAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var due = await db.WebhookEvents.AsNoTracking()
            .Where(e => e.Status == WebhookEventStatus.Pending || e.Status == WebhookEventStatus.Failed || e.Status == WebhookEventStatus.Processing)
            .Where(e => e.NextAttemptAt == null || e.NextAttemptAt <= now)
            .OrderBy(e => e.StripeCreatedAt).ThenBy(e => e.ReceivedAt)
            .Select(e => e.Id)
            .Take(50)
            .ToListAsync(ct);

        var attempted = 0;
        foreach (var id in due)
            if (await ProcessAsync(id, ct)) attempted++;
        return attempted;
    }

    /// <summary>Claims and processes one event. Returns false if another worker already holds it.</summary>
    public async Task<bool> ProcessAsync(Guid eventId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var claimUntil = now + ClaimTimeout;

        // Atomic claim: only one worker's UPDATE can match, so an event is never applied concurrently.
        var claimed = await db.WebhookEvents
            .Where(e => e.Id == eventId
                && (e.Status == WebhookEventStatus.Pending || e.Status == WebhookEventStatus.Failed || e.Status == WebhookEventStatus.Processing)
                && (e.NextAttemptAt == null || e.NextAttemptAt <= now))
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, WebhookEventStatus.Processing)
                .SetProperty(e => e.Attempts, e => e.Attempts + 1)
                .SetProperty(e => e.NextAttemptAt, claimUntil), ct);
        if (claimed == 0) return false;

        db.ClearTracking();
        var evt = await db.WebhookEvents.AsNoTracking().FirstAsync(e => e.Id == eventId, ct);

        WebhookEventStatus status;
        string? error = null;
        DateTimeOffset? nextAttempt = null;
        try
        {
            status = await HandleAsync(evt, ct) ? WebhookEventStatus.Processed : WebhookEventStatus.Ignored;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            db.ClearTracking();
            error = ex.Message;
            var max = options.Value.WebhookMaxAttempts;
            if (evt.Attempts >= max)
            {
                status = WebhookEventStatus.DeadLetter;
                log.LogError(ex, "Webhook {EventId} ({Type}) dead-lettered after {Attempts} attempts", evt.StripeEventId, evt.Type, evt.Attempts);
            }
            else
            {
                status = WebhookEventStatus.Failed;
                nextAttempt = DateTimeOffset.UtcNow + Backoff(evt.Attempts);
                log.LogWarning(ex, "Webhook {EventId} ({Type}) failed on attempt {Attempts}; retrying at {Next}", evt.StripeEventId, evt.Type, evt.Attempts, nextAttempt);
            }
        }

        DateTimeOffset? processedAt = status is WebhookEventStatus.Processed or WebhookEventStatus.Ignored ? DateTimeOffset.UtcNow : null;
        await db.WebhookEvents.Where(e => e.Id == eventId).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.Status, status)
            .SetProperty(e => e.LastError, error)
            .SetProperty(e => e.NextAttemptAt, nextAttempt)
            .SetProperty(e => e.ProcessedAt, processedAt), ct);
        return true;
    }

    /// <summary>Exponential backoff: 10s, 20s, 40s, 80s…</summary>
    public static TimeSpan Backoff(int attempts) => TimeSpan.FromSeconds(5 * Math.Pow(2, Math.Clamp(attempts, 1, 10)));

    /// <summary>Returns false when the event type is not one we act on.</summary>
    private async Task<bool> HandleAsync(WebhookEvent evt, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(evt.Payload);
        var obj = doc.RootElement.GetProperty("data").GetProperty("object");
        string? Str(string name) => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var id = Str("id");

        // The payload is only used to find *which* object changed. Its state is always re-read
        // from the provider, so a stale or out-of-order event cannot overwrite newer data.
        switch (evt.Type)
        {
            case var t when t.StartsWith("customer.subscription."):
                if (id is not null) await sync.SyncSubscriptionAsync(id, ct);
                return true;

            case var t when t.StartsWith("invoice."):
                if (id is not null) await sync.SyncInvoiceAsync(id, ct);
                return true;

            case var t when t.StartsWith("payment_intent."):
                if (id is not null) await sync.SyncPaymentAsync(id, ct);
                return true;

            case "charge.refunded":
                if (Str("payment_intent") is { } pi) await sync.SyncPaymentAsync(pi, ct);
                return true;

            case "checkout.session.completed":
                if (Str("subscription") is { } subId) await sync.SyncSubscriptionAsync(subId, ct);
                return true;

            default:
                return false;
        }
    }

    /// <summary>Admin replay: put an event back in the queue with a fresh attempt budget.</summary>
    public async Task<bool> RequeueAsync(Guid eventId, CancellationToken ct) =>
        await db.WebhookEvents.Where(e => e.Id == eventId && e.Status != WebhookEventStatus.Processing)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, WebhookEventStatus.Pending)
                .SetProperty(e => e.Attempts, 0)
                .SetProperty(e => e.LastError, (string?)null)
                .SetProperty(e => e.NextAttemptAt, (DateTimeOffset?)null), ct) > 0;
}
