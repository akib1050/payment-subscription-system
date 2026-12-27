using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PaymentHub.Domain;

namespace PaymentHub.Application;

public record CheckoutResult(Guid SubscriptionId, string Status, string? ClientSecret, string IntentType);

/// <summary>
/// Customer-facing subscription operations. Each mutating method takes the caller's idempotency
/// key and derives the provider key from it, so a retried request can never create a second charge.
/// </summary>
public class SubscriptionService(IAppDbContext db, IPaymentGateway gateway, BillingSync sync, IOptions<BillingOptions> options)
{
    public async Task<CheckoutResult> StartCheckoutAsync(Guid userId, Guid priceId, string? promoCode, string idempotencyKey, CancellationToken ct)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct) ?? throw AppException.NotFound("User not found.");
        var price = await db.Prices.Include(p => p.Plan).FirstOrDefaultAsync(p => p.Id == priceId && p.Plan.IsActive, ct)
            ?? throw AppException.NotFound("Price not found.");
        if (price.StripePriceId is null) throw new AppException(503, "This plan is not available for purchase yet.");

        var existing = await db.Subscriptions.Where(s => s.UserId == userId).ToListAsync(ct);
        if (existing.Any(s => s.IsLive && s.Status != SubscriptionStatus.Incomplete))
            throw AppException.Conflict("You already have a subscription. Change your plan instead.");

        if (user.StripeCustomerId is null)
        {
            user.StripeCustomerId = await gateway.CreateCustomerAsync(user.Id, user.Email, user.FullName, $"customer:{user.Id}", ct);
            await db.SaveChangesAsync(ct);
        }

        // Trials are for first-time subscribers only.
        var trialDays = existing.Any(s => s.Status != SubscriptionStatus.IncompleteExpired && s.Status != SubscriptionStatus.Incomplete)
            ? 0 : options.Value.TrialDays;

        var result = await gateway.CreateSubscriptionAsync(
            new CreateSubscriptionRequest(user.StripeCustomerId, price.StripePriceId, trialDays, promoCode, user.Id),
            $"checkout:{user.Id}:{idempotencyKey}", ct);

        var sub = await sync.ApplyAsync(result.Subscription, ct)
            ?? throw new InvalidOperationException("Subscription was created but could not be stored.");

        // Void checkouts the customer abandoned, so they never end up with two subscriptions. This runs
        // *after* the create on purpose: a retry with the same key gets the original subscription back
        // from the provider, and cancelling first would have voided the very one being returned.
        foreach (var abandoned in existing.Where(s => s.Status == SubscriptionStatus.Incomplete && s.Id != sub.Id))
        {
            var canceled = await gateway.CancelNowAsync(abandoned.StripeSubscriptionId, $"abandon:{abandoned.StripeSubscriptionId}", ct);
            await sync.ApplyAsync(canceled, ct);
        }
        return new CheckoutResult(sub.Id, sub.Status.ToString(), result.ClientSecret, result.IntentType);
    }

    public async Task<Subscription?> GetCurrentAsync(Guid userId, CancellationToken ct)
    {
        var subs = await db.Subscriptions.Include(s => s.Price).ThenInclude(p => p.Plan)
            .Where(s => s.UserId == userId).ToListAsync(ct);
        // Client-side ordering keeps this provider-agnostic; a user only ever has a handful of rows.
        return subs.Where(s => s.IsLive && s.Status != SubscriptionStatus.Incomplete)
            .OrderByDescending(s => s.CreatedAt).FirstOrDefault();
    }

    public async Task<ProrationPreview> PreviewChangeAsync(Guid userId, Guid newPriceId, CancellationToken ct)
    {
        var (sub, price, user) = await LoadChangeAsync(userId, newPriceId, ct);
        return await gateway.PreviewPriceChangeAsync(user.StripeCustomerId!, sub.StripeSubscriptionId, price.StripePriceId!, ct);
    }

    public async Task<Subscription> ChangePlanAsync(Guid userId, Guid newPriceId, string idempotencyKey, CancellationToken ct)
    {
        var (sub, price, _) = await LoadChangeAsync(userId, newPriceId, ct);
        var snapshot = await gateway.ChangePriceAsync(sub.StripeSubscriptionId, price.StripePriceId!, $"change:{sub.Id}:{idempotencyKey}", ct);
        return await ApplyAndReloadAsync(snapshot, ct);
    }

    public async Task<Subscription> SetCancelAtPeriodEndAsync(Guid userId, bool cancel, string idempotencyKey, CancellationToken ct)
    {
        var sub = await RequireCurrentAsync(userId, ct);
        if (sub.CancelAtPeriodEnd == cancel)
            throw AppException.Conflict(cancel ? "Subscription is already set to cancel." : "Subscription is not pending cancellation.");
        var snapshot = await gateway.SetCancelAtPeriodEndAsync(sub.StripeSubscriptionId, cancel, $"{(cancel ? "cancel" : "resume")}:{sub.Id}:{idempotencyKey}", ct);
        return await ApplyAndReloadAsync(snapshot, ct);
    }

    private async Task<(Subscription Sub, Price NewPrice, User User)> LoadChangeAsync(Guid userId, Guid newPriceId, CancellationToken ct)
    {
        var sub = await RequireCurrentAsync(userId, ct);
        var price = await db.Prices.Include(p => p.Plan).FirstOrDefaultAsync(p => p.Id == newPriceId && p.Plan.IsActive, ct)
            ?? throw AppException.NotFound("Price not found.");
        if (price.StripePriceId is null) throw new AppException(503, "This plan is not available for purchase yet.");
        if (price.Id == sub.PriceId) throw AppException.BadRequest("You are already on this plan.");
        var user = await db.Users.FirstAsync(u => u.Id == userId, ct);
        return (sub, price, user);
    }

    private async Task<Subscription> RequireCurrentAsync(Guid userId, CancellationToken ct) =>
        await GetCurrentAsync(userId, ct) ?? throw AppException.NotFound("You do not have an active subscription.");

    private async Task<Subscription> ApplyAndReloadAsync(SubscriptionSnapshot snapshot, CancellationToken ct)
    {
        var sub = await sync.ApplyAsync(snapshot, ct) ?? throw new InvalidOperationException("Subscription could not be stored.");
        await db.Subscriptions.Entry(sub).Reference(s => s.Price).Query().Include(p => p.Plan).LoadAsync(ct);
        return sub;
    }
}
