using Microsoft.EntityFrameworkCore;
using PaymentHub.Domain;

namespace PaymentHub.Application;

/// <summary>Admin actions that move money or end subscriptions. Every one is audited.</summary>
public class AdminService(IAppDbContext db, IPaymentGateway gateway, BillingSync sync)
{
    public async Task<Payment> RefundAsync(Guid actorId, Guid paymentId, long? amount, string? reason, string idempotencyKey, CancellationToken ct)
    {
        var payment = await db.Payments.FirstOrDefaultAsync(p => p.Id == paymentId, ct) ?? throw AppException.NotFound("Payment not found.");
        var refundable = payment.Amount - payment.AmountRefunded;
        if (payment.Status is not (PaymentStatus.Succeeded or PaymentStatus.PartiallyRefunded) || refundable <= 0)
            throw AppException.Conflict("This payment cannot be refunded.");
        if (amount is <= 0 || amount > refundable)
            throw AppException.BadRequest($"Refund amount must be between 1 and {refundable} (minor units).");

        await gateway.RefundAsync(payment.StripePaymentIntentId, amount, reason, $"refund:{payment.Id}:{idempotencyKey}", ct);
        Audit(actorId, "payment.refund", nameof(Payment), payment.Id, $"amount={amount ?? refundable} reason={reason}");
        await db.SaveChangesAsync(ct);

        // Reflect the refund immediately; the charge.refunded webhook will converge on the same state.
        return await sync.SyncPaymentAsync(payment.StripePaymentIntentId, ct) ?? payment;
    }

    public async Task<Subscription> CancelSubscriptionAsync(Guid actorId, Guid subscriptionId, bool immediately, string idempotencyKey, CancellationToken ct)
    {
        var sub = await db.Subscriptions.FirstOrDefaultAsync(s => s.Id == subscriptionId, ct) ?? throw AppException.NotFound("Subscription not found.");
        if (!sub.IsLive) throw AppException.Conflict("Subscription has already ended.");

        var key = $"admin-cancel:{sub.Id}:{idempotencyKey}";
        var snapshot = immediately
            ? await gateway.CancelNowAsync(sub.StripeSubscriptionId, key, ct)
            : await gateway.SetCancelAtPeriodEndAsync(sub.StripeSubscriptionId, true, key, ct);
        Audit(actorId, immediately ? "subscription.cancel_now" : "subscription.cancel_at_period_end", nameof(Subscription), sub.Id, null);
        await db.SaveChangesAsync(ct);
        return await sync.ApplyAsync(snapshot, ct) ?? sub;
    }

    public async Task<Invoice> RetryInvoiceAsync(Guid actorId, Guid invoiceId, string idempotencyKey, CancellationToken ct)
    {
        var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, ct) ?? throw AppException.NotFound("Invoice not found.");
        if (invoice.Status != InvoiceStatus.Open) throw AppException.Conflict("Only open invoices can be retried.");

        await gateway.PayInvoiceAsync(invoice.StripeInvoiceId, $"retry:{invoice.Id}:{idempotencyKey}", ct);
        Audit(actorId, "invoice.retry", nameof(Invoice), invoice.Id, null);
        await db.SaveChangesAsync(ct);
        return await sync.SyncInvoiceAsync(invoice.StripeInvoiceId, ct) ?? invoice;
    }

    private void Audit(Guid actorId, string action, string entityType, Guid entityId, string? details) =>
        db.AuditLogs.Add(new AuditLog { ActorUserId = actorId, Action = action, EntityType = entityType, EntityId = entityId.ToString(), Details = details });
}
