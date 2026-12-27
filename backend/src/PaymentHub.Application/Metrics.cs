using Microsoft.EntityFrameworkCore;
using PaymentHub.Domain;

namespace PaymentHub.Application;

public record Kpi(decimal Value, decimal Previous)
{
    /// <summary>Percent change vs. the previous period; null when there is no baseline.</summary>
    public decimal? ChangePercent => Previous == 0 ? null : Math.Round((Value - Previous) / Math.Abs(Previous) * 100, 1);
}

public record MrrPoint(DateOnly Date, long Mrr);
public record PlanMrr(string Plan, long Mrr, int Subscribers);

public record DashboardMetrics(
    string Currency, int RangeDays,
    Kpi Mrr, Kpi Arr, Kpi ActiveSubscriptions, Kpi ActiveTrials, Kpi NewCustomers,
    Kpi NetRevenue, Kpi FailedPayments, Kpi ChurnRate, Kpi RenewalRate,
    IReadOnlyList<MrrPoint> MrrSeries, IReadOnlyList<PlanMrr> MrrByPlan,
    long SubscriptionRevenue, long OneTimeRevenue);

/// <summary>Pure subscription maths, kept free of I/O so it can be unit tested directly.</summary>
public static class MetricsCalculator
{
    /// <summary>Was the subscription a paying, non-ended subscription at <paramref name="at"/>?</summary>
    public static bool IsPayingAt(Subscription s, DateTimeOffset at) =>
        s.Status is not (SubscriptionStatus.Incomplete or SubscriptionStatus.IncompleteExpired)
        && s.CreatedAt <= at
        && (s.TrialEnd is null || s.TrialEnd <= at)
        && (s.EndedAt is null || s.EndedAt > at);

    public static bool IsTrialingAt(Subscription s, DateTimeOffset at) =>
        s.Status is not (SubscriptionStatus.Incomplete or SubscriptionStatus.IncompleteExpired)
        && s.CreatedAt <= at && s.TrialEnd > at && (s.EndedAt is null || s.EndedAt > at);

    public static long MrrAt(IEnumerable<Subscription> subs, DateTimeOffset at) =>
        subs.Where(s => IsPayingAt(s, at)).Sum(s => s.Price.MonthlyAmount);

    /// <summary>Share of subscriptions paying at <paramref name="from"/> that ended by <paramref name="to"/>, in percent.</summary>
    public static decimal ChurnRate(IReadOnlyCollection<Subscription> subs, DateTimeOffset from, DateTimeOffset to)
    {
        var atStart = subs.Where(s => IsPayingAt(s, from)).ToList();
        if (atStart.Count == 0) return 0;
        var churned = atStart.Count(s => s.EndedAt is not null && s.EndedAt <= to);
        return Math.Round(churned * 100m / atStart.Count, 1);
    }
}

public class MetricsService(IAppDbContext db)
{
    public async Task<DashboardMetrics> GetAsync(int rangeDays, CancellationToken ct)
    {
        rangeDays = Math.Clamp(rangeDays, 7, 365);
        var now = DateTimeOffset.UtcNow;
        var start = now.AddDays(-rangeDays);
        var prevStart = start.AddDays(-rangeDays);

        // Portfolio-scale data: load once and compute in memory rather than hand-writing SQL per KPI.
        var subs = await db.Subscriptions.AsNoTracking().Include(s => s.Price).ThenInclude(p => p.Plan).ToListAsync(ct);
        var userDates = await db.Users.AsNoTracking().Where(u => u.Role == UserRole.Customer).Select(u => u.CreatedAt).ToListAsync(ct);
        var payments = (await db.Payments.AsNoTracking()
                .Select(p => new { p.CreatedAt, p.Amount, p.AmountRefunded, p.Status, p.InvoiceId }).ToListAsync(ct))
            .Where(p => p.CreatedAt >= prevStart).ToList();
        var renewals = (await db.Invoices.AsNoTracking().Where(i => i.BillingReason == "subscription_cycle")
                .Select(i => new { i.CreatedAt, i.Status }).ToListAsync(ct))
            .Where(i => i.CreatedAt >= prevStart).ToList();

        bool Paid(PaymentStatus s) => s is PaymentStatus.Succeeded or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded;
        decimal Net(DateTimeOffset from, DateTimeOffset to) =>
            payments.Where(p => p.CreatedAt >= from && p.CreatedAt < to && Paid(p.Status)).Sum(p => p.Amount - p.AmountRefunded);
        decimal Failed(DateTimeOffset from, DateTimeOffset to) =>
            payments.Count(p => p.CreatedAt >= from && p.CreatedAt < to && p.Status == PaymentStatus.Failed);
        decimal RenewalRate(DateTimeOffset from, DateTimeOffset to)
        {
            var window = renewals.Where(i => i.CreatedAt >= from && i.CreatedAt < to && i.Status != InvoiceStatus.Draft).ToList();
            return window.Count == 0 ? 0 : Math.Round(window.Count(i => i.Status == InvoiceStatus.Paid) * 100m / window.Count, 1);
        }

        var mrrNow = MetricsCalculator.MrrAt(subs, now);
        var mrrPrev = MetricsCalculator.MrrAt(subs, start);

        var series = Enumerable.Range(0, rangeDays + 1)
            .Select(i => start.AddDays(i))
            .Select(d => new MrrPoint(DateOnly.FromDateTime(d.UtcDateTime), MetricsCalculator.MrrAt(subs, d)))
            .ToList();

        var byPlan = subs.Where(s => MetricsCalculator.IsPayingAt(s, now))
            .GroupBy(s => s.Price.Plan.Name)
            .Select(g => new PlanMrr(g.Key, g.Sum(s => s.Price.MonthlyAmount), g.Count()))
            .OrderByDescending(p => p.Mrr).ToList();

        var inRange = payments.Where(p => p.CreatedAt >= start && Paid(p.Status)).ToList();

        return new DashboardMetrics(
            Currency: "usd", RangeDays: rangeDays,
            Mrr: new Kpi(mrrNow, mrrPrev),
            Arr: new Kpi(mrrNow * 12, mrrPrev * 12),
            ActiveSubscriptions: new Kpi(subs.Count(s => MetricsCalculator.IsPayingAt(s, now)), subs.Count(s => MetricsCalculator.IsPayingAt(s, start))),
            ActiveTrials: new Kpi(subs.Count(s => MetricsCalculator.IsTrialingAt(s, now)), subs.Count(s => MetricsCalculator.IsTrialingAt(s, start))),
            NewCustomers: new Kpi(userDates.Count(d => d >= start), userDates.Count(d => d >= prevStart && d < start)),
            NetRevenue: new Kpi(Net(start, now), Net(prevStart, start)),
            FailedPayments: new Kpi(Failed(start, now), Failed(prevStart, start)),
            ChurnRate: new Kpi(MetricsCalculator.ChurnRate(subs, start, now), MetricsCalculator.ChurnRate(subs, prevStart, start)),
            RenewalRate: new Kpi(RenewalRate(start, now), RenewalRate(prevStart, start)),
            MrrSeries: series, MrrByPlan: byPlan,
            SubscriptionRevenue: inRange.Where(p => p.InvoiceId != null).Sum(p => p.Amount - p.AmountRefunded),
            OneTimeRevenue: inRange.Where(p => p.InvoiceId == null).Sum(p => p.Amount - p.AmountRefunded));
    }
}
