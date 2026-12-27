using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PaymentHub.Domain;

namespace PaymentHub.Application;

/// <summary>
/// Reconciles local billing rows with the provider. Every method fetches the object's *current*
/// state and upserts it, so applying the same event twice, or events out of order, converges on
/// the same result.
/// </summary>
public class BillingSync(IAppDbContext db, IPaymentGateway gateway, ILogger<BillingSync> log)
{
    public async Task<Subscription?> SyncSubscriptionAsync(string stripeSubscriptionId, CancellationToken ct)
    {
        var snapshot = await gateway.GetSubscriptionAsync(stripeSubscriptionId, ct);
        return snapshot is null ? null : await ApplyAsync(snapshot, ct);
    }

    public Task<Subscription?> ApplyAsync(SubscriptionSnapshot s, CancellationToken ct) => UpsertAsync(async () =>
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.StripeCustomerId == s.CustomerId, ct);
        var price = await db.Prices.FirstOrDefaultAsync(p => p.StripePriceId == s.PriceId, ct);
        if (user is null || price is null)
        {
            log.LogWarning("Skipping subscription {Id}: unknown customer {Customer} or price {Price}", s.Id, s.CustomerId, s.PriceId);
            return null;
        }

        var sub = await db.Subscriptions.FirstOrDefaultAsync(x => x.StripeSubscriptionId == s.Id, ct);
        if (sub is null)
        {
            sub = new Subscription { StripeSubscriptionId = s.Id, UserId = user.Id };
            db.Subscriptions.Add(sub);
        }

        sub.PriceId = price.Id;
        sub.Status = s.Status;
        sub.CurrentPeriodStart = s.CurrentPeriodStart;
        sub.CurrentPeriodEnd = s.CurrentPeriodEnd;
        sub.CancelAtPeriodEnd = s.CancelAtPeriodEnd;
        sub.TrialEnd = s.TrialEnd;
        sub.CanceledAt = s.CanceledAt;
        sub.EndedAt = s.EndedAt;
        sub.DefaultPaymentMethodId = s.DefaultPaymentMethodId;
        sub.CreatedAt = s.Created;
        sub.UpdatedAt = DateTimeOffset.UtcNow;
        return sub;
    }, ct);

    public async Task<Invoice?> SyncInvoiceAsync(string stripeInvoiceId, CancellationToken ct)
    {
        var s = await gateway.GetInvoiceAsync(stripeInvoiceId, ct);
        if (s is null) return null;

        // The subscription may not exist locally yet if this event overtook subscription.created.
        if (s.SubscriptionId is not null) await SyncSubscriptionAsync(s.SubscriptionId, ct);

        return await UpsertAsync(async () =>
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.StripeCustomerId == s.CustomerId, ct);
            if (user is null)
            {
                log.LogWarning("Skipping invoice {Id}: unknown customer {Customer}", s.Id, s.CustomerId);
                return null;
            }

            var invoice = await db.Invoices.Include(i => i.Lines).FirstOrDefaultAsync(i => i.StripeInvoiceId == s.Id, ct);
            if (invoice is null)
            {
                invoice = new Invoice { StripeInvoiceId = s.Id, UserId = user.Id };
                db.Invoices.Add(invoice);
            }

            invoice.SubscriptionId = s.SubscriptionId is null ? null
                : (await db.Subscriptions.FirstOrDefaultAsync(x => x.StripeSubscriptionId == s.SubscriptionId, ct))?.Id;
            invoice.Number = s.Number;
            invoice.Status = s.Status;
            invoice.AmountDue = s.AmountDue;
            invoice.AmountPaid = s.AmountPaid;
            invoice.Subtotal = s.Subtotal;
            invoice.Total = s.Total;
            invoice.Currency = s.Currency;
            invoice.BillingReason = s.BillingReason;
            invoice.PeriodStart = s.PeriodStart;
            invoice.PeriodEnd = s.PeriodEnd;
            invoice.HostedInvoiceUrl = s.HostedInvoiceUrl;
            invoice.InvoicePdfUrl = s.InvoicePdfUrl;
            invoice.StripePaymentIntentId = s.PaymentIntentId ?? invoice.StripePaymentIntentId;
            invoice.CreatedAt = s.Created;
            invoice.PaidAt = s.PaidAt;

            db.InvoiceLines.RemoveRange(invoice.Lines);
            invoice.Lines = s.Lines.Select(l => new InvoiceLine
            { InvoiceId = invoice.Id, Description = l.Description, Amount = l.Amount, Quantity = l.Quantity }).ToList();
            db.InvoiceLines.AddRange(invoice.Lines);

            // Link a payment that arrived before its invoice.
            if (invoice.StripePaymentIntentId is not null)
            {
                var payment = await db.Payments.FirstOrDefaultAsync(p => p.StripePaymentIntentId == invoice.StripePaymentIntentId, ct);
                if (payment is not null) payment.InvoiceId = invoice.Id;
            }
            return invoice;
        }, ct);
    }

    public async Task<Payment?> SyncPaymentAsync(string paymentIntentId, CancellationToken ct)
    {
        var s = await gateway.GetPaymentAsync(paymentIntentId, ct);
        if (s is null) return null;
        var refunds = s.AmountRefunded > 0 ? await gateway.ListRefundsAsync(paymentIntentId, ct) : [];

        return await UpsertAsync(async () =>
        {
            var user = s.CustomerId is null ? null : await db.Users.FirstOrDefaultAsync(u => u.StripeCustomerId == s.CustomerId, ct);
            if (user is null)
            {
                log.LogWarning("Skipping payment {Id}: unknown customer {Customer}", s.PaymentIntentId, s.CustomerId);
                return null;
            }

            var payment = await db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.StripePaymentIntentId == s.PaymentIntentId, ct);
            if (payment is null)
            {
                payment = new Payment { StripePaymentIntentId = s.PaymentIntentId, UserId = user.Id };
                db.Payments.Add(payment);
            }

            payment.StripeChargeId = s.ChargeId;
            payment.Amount = s.Amount;
            payment.AmountRefunded = s.AmountRefunded;
            payment.Currency = s.Currency;
            payment.Status = EffectiveStatus(s);
            payment.Description = s.Description;
            payment.CardBrand = s.CardBrand;
            payment.CardLast4 = s.CardLast4;
            payment.FailureCode = s.FailureCode;
            payment.FailureMessage = s.FailureMessage;
            payment.CreatedAt = s.Created;
            // Link an invoice that arrived before its payment.
            payment.InvoiceId ??= (await db.Invoices.FirstOrDefaultAsync(i => i.StripePaymentIntentId == s.PaymentIntentId, ct))?.Id;

            foreach (var r in refunds)
            {
                var refund = payment.Refunds.FirstOrDefault(x => x.StripeRefundId == r.Id);
                if (refund is null)
                {
                    refund = new Refund { StripeRefundId = r.Id, PaymentId = payment.Id };
                    payment.Refunds.Add(refund);
                    db.Refunds.Add(refund);
                }
                refund.Amount = r.Amount;
                refund.Reason = r.Reason;
                refund.Status = r.Status;
                refund.CreatedAt = r.Created;
            }
            return payment;
        }, ct);
    }

    public static PaymentStatus EffectiveStatus(PaymentSnapshot s) => s.Status != PaymentStatus.Succeeded || s.AmountRefunded <= 0
        ? s.Status
        : s.AmountRefunded >= s.Amount ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;

    /// <summary>
    /// Runs a find-or-create block and saves. If a concurrent writer inserted the same row first
    /// (unique constraint) or changed it (concurrency token), the block is re-run against fresh state.
    /// </summary>
    private async Task<T?> UpsertAsync<T>(Func<Task<T?>> apply, CancellationToken ct) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var entity = await apply();
                await db.SaveChangesAsync(ct);
                return entity;
            }
            catch (DbUpdateException) when (attempt < 3)
            {
                db.ClearTracking();
            }
        }
    }
}
