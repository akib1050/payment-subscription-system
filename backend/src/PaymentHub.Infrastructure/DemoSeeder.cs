using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PaymentHub.Domain;

namespace PaymentHub.Infrastructure;

/// <summary>
/// Fills an empty installation with made-up customers, subscriptions, payments and webhook events so the
/// admin screens have something to show. Enabled with Demo:SeedData=true. Nothing here exists in Stripe:
/// every id starts with "demo_", and the accounts have no password so nobody can sign in as them.
/// </summary>
public class DemoSeeder(AppDbContext db, ILogger<DemoSeeder> log)
{
    public const string EmailDomain = "@demo.paymenthub.dev";

    private static readonly string[] Names =
    [
        "Olivia Bennett", "Noah Fischer", "Amara Okafor", "Liam Carter", "Sofia Rossi", "Ethan Park", "Mia Novak",
        "Lucas Meyer", "Aisha Rahman", "Mateo Alvarez", "Chloe Dubois", "Arjun Mehta", "Emma Lindqvist", "Kenji Sato",
        "Zara Hussain", "Daniel Kowalski", "Isla Morgan", "Tomas Silva", "Nora Jensen", "Samuel Adeyemi",
        "Leila Haddad", "Oscar Nilsson", "Priya Nair", "Felix Wagner", "Hana Kim", "Marco Bianchi", "Ruby Clarke",
        "Jonas Becker", "Fatima Zahra", "Victor Moreau", "Anika Das", "Hugo Martin", "Elena Petrova", "Caleb Wright",
        "Yuki Tanaka", "Ines Garcia", "Omar Farouk", "Greta Holm", "Rafael Costa", "Maya Cohen",
    ];

    private static readonly (string Brand, string Last4)[] Cards =
        [("visa", "4242"), ("mastercard", "5454"), ("amex", "0005"), ("visa", "1881"), ("mastercard", "4444")];

    public async Task SeedAsync(CancellationToken ct = default)
    {
        if (await db.Users.AnyAsync(u => u.Email.EndsWith(EmailDomain), ct)) return;
        var prices = await db.Prices.Include(p => p.Plan).ToListAsync(ct);
        if (prices.Count == 0) return;

        var random = new Random(20261227);   // fixed seed: the same data every time
        var now = DateTimeOffset.UtcNow;
        var sequence = 0;
        string Id(string prefix) => $"{prefix}_demo_{++sequence:D5}";

        Price Pick()
        {
            var roll = random.Next(100);
            var key = roll < 45 ? "starter" : roll < 85 ? "pro" : "enterprise";
            var interval = random.Next(100) < 25 ? BillingInterval.Year : BillingInterval.Month;
            return prices.FirstOrDefault(p => p.Plan.Key == key && p.Interval == interval) ?? prices[random.Next(prices.Count)];
        }

        var payments = new List<Payment>();
        var events = new List<WebhookEvent>();

        for (var i = 0; i < Names.Length; i++)
        {
            // 0-3 trialing, 4-5 past due, 6-10 ended, 11-13 cancelling at period end, the rest active.
            var kind = i < 4 ? "trial" : i < 6 ? "pastdue" : i < 11 ? "ended" : i < 14 ? "cancelling" : "active";
            var price = Pick();
            if (kind == "pastdue") price = prices.FirstOrDefault(p => p.Plan.Key == price.Plan.Key && p.Interval == BillingInterval.Month) ?? price;
            var card = Cards[random.Next(Cards.Length)];
            var created = kind switch
            {
                "trial" => now.AddDays(-random.Next(1, 6)).AddHours(-random.Next(24)),
                "pastdue" => now.AddMonths(-random.Next(2, 4)).AddDays(-random.Next(1, 4)),
                _ => now.AddDays(-random.Next(8, 150)).AddHours(-random.Next(24)),
            };

            var user = new User
            {
                Email = Names[i].ToLowerInvariant().Replace(' ', '.') + EmailDomain,
                FullName = Names[i],
                StripeCustomerId = Id("cus"),
                CreatedAt = created,
            };
            var subscription = new Subscription
            {
                User = user, Price = price, StripeSubscriptionId = Id("sub"),
                Status = SubscriptionStatus.Active, CreatedAt = created, UpdatedAt = now,
                DefaultPaymentMethodId = Id("pm"),
            };
            db.Add(subscription);
            events.Add(Event("customer.subscription.created", subscription.StripeSubscriptionId, created));

            DateTimeOffset Next(DateTimeOffset from) => price.Interval == BillingInterval.Year ? from.AddYears(1) : from.AddMonths(1);

            if (kind == "trial")
            {
                subscription.Status = SubscriptionStatus.Trialing;
                subscription.TrialEnd = created.AddDays(7);
                subscription.CurrentPeriodStart = created;
                subscription.CurrentPeriodEnd = created.AddDays(7);
                continue;
            }

            DateTimeOffset? ended = kind == "ended" ? created.AddDays(random.Next(20, Math.Max(21, (int)(now - created).TotalDays))) : null;
            if (ended > now) ended = now.AddDays(-1);
            var until = ended ?? now;

            var cycle = 0;
            for (var start = created; start <= until; start = Next(start), cycle++)
            {
                var failed = kind == "pastdue" && Next(start) > until;   // the latest renewal did not go through
                var invoice = new Invoice
                {
                    User = user, Subscription = subscription, StripeInvoiceId = Id("in"), Number = $"DEMO-{sequence:D5}",
                    Status = failed ? InvoiceStatus.Open : InvoiceStatus.Paid,
                    AmountDue = price.Amount, AmountPaid = failed ? 0 : price.Amount, Subtotal = price.Amount, Total = price.Amount,
                    BillingReason = cycle == 0 ? "subscription_create" : "subscription_cycle",
                    PeriodStart = start, PeriodEnd = Next(start), CreatedAt = start, PaidAt = failed ? null : start,
                    StripePaymentIntentId = Id("pi"),
                    Lines = [new InvoiceLine { Description = $"{price.Plan.Name} plan ({(price.Interval == BillingInterval.Year ? "yearly" : "monthly")})", Amount = price.Amount }],
                };
                var payment = new Payment
                {
                    User = user, Invoice = invoice, StripePaymentIntentId = invoice.StripePaymentIntentId, StripeChargeId = Id("ch"),
                    Amount = price.Amount, Status = failed ? PaymentStatus.Failed : PaymentStatus.Succeeded,
                    Description = $"{price.Plan.Name} subscription", CardBrand = card.Brand, CardLast4 = card.Last4,
                    FailureCode = failed ? "card_declined" : null, FailureMessage = failed ? "Your card was declined." : null,
                    CreatedAt = start,
                };
                db.Add(payment);
                payments.Add(payment);
                events.Add(Event(failed ? "invoice.payment_failed" : "invoice.paid", invoice.StripeInvoiceId, start.AddSeconds(4)));

                subscription.CurrentPeriodStart = start;
                subscription.CurrentPeriodEnd = Next(start);
            }

            switch (kind)
            {
                case "pastdue":
                    subscription.Status = SubscriptionStatus.PastDue;
                    break;
                case "cancelling":
                    subscription.CancelAtPeriodEnd = true;
                    subscription.CanceledAt = now.AddDays(-random.Next(1, 6));
                    break;
                case "ended":
                    subscription.Status = SubscriptionStatus.Canceled;
                    subscription.CanceledAt = subscription.EndedAt = ended;
                    events.Add(Event("customer.subscription.deleted", subscription.StripeSubscriptionId, ended!.Value));
                    break;
            }
        }

        // A few refunds and one-time charges so every payment status appears.
        var refundable = payments.Where(p => p.Status == PaymentStatus.Succeeded).OrderByDescending(p => p.CreatedAt).ToList();
        for (var i = 0; i < 4 && i * 7 + 3 < refundable.Count; i++)
        {
            var payment = refundable[i * 7 + 3];
            var partial = i % 2 == 1;
            var amount = partial ? payment.Amount / 2 : payment.Amount;
            payment.AmountRefunded = amount;
            payment.Status = partial ? PaymentStatus.PartiallyRefunded : PaymentStatus.Refunded;
            payment.Refunds.Add(new Refund
            {
                StripeRefundId = Id("re"), Amount = amount, Reason = "requested_by_customer",
                Status = RefundStatus.Succeeded, CreatedAt = payment.CreatedAt.AddDays(2),
            });
            events.Add(Event("charge.refunded", payment.StripeChargeId!, payment.CreatedAt.AddDays(2)));
        }

        var customers = db.ChangeTracker.Entries<User>().Select(e => e.Entity).ToList();
        for (var i = 0; i < 6; i++)
        {
            var card = Cards[random.Next(Cards.Length)];
            var at = now.AddDays(-random.Next(1, 60)).AddHours(-random.Next(24));
            var intentId = Id("pi");
            db.Add(new Payment
            {
                User = customers[random.Next(customers.Count)], StripePaymentIntentId = intentId, StripeChargeId = Id("ch"),
                Amount = i % 2 == 0 ? 9900 : 24900, Status = PaymentStatus.Succeeded,
                Description = i % 2 == 0 ? "Onboarding session" : "Data migration", CardBrand = card.Brand, CardLast4 = card.Last4, CreatedAt = at,
            });
            events.Add(Event("payment_intent.succeeded", intentId, at.AddSeconds(3)));
        }

        // The webhook inbox: mostly processed, plus the states an operator has to deal with.
        events.Add(Event("customer.created", Id("cus"), now.AddHours(-30), WebhookEventStatus.Ignored));
        events.Add(Event("customer.updated", Id("cus"), now.AddHours(-9), WebhookEventStatus.Ignored));
        var retrying = Event("invoice.paid", Id("in"), now.AddMinutes(-50), WebhookEventStatus.Failed);
        (retrying.Attempts, retrying.LastError, retrying.ProcessedAt) = (2, "Stripe request timed out.", null);
        retrying.NextAttemptAt = now.AddDays(30);   // far enough out that the worker leaves the example alone
        var dead = Event("customer.subscription.updated", Id("sub"), now.AddHours(-20), WebhookEventStatus.DeadLetter);
        (dead.Attempts, dead.LastError, dead.ProcessedAt) = (5, "No such subscription: 'sub_demo_missing'", null);
        events.AddRange([retrying, dead]);
        db.AddRange(events.Where(e => e.ReceivedAt <= now));

        await db.SaveChangesAsync(ct);
        log.LogInformation("Seeded demo data: {Customers} customers, {Payments} payments, {Events} webhook events",
            Names.Length, payments.Count + 6, events.Count);

        WebhookEvent Event(string type, string objectId, DateTimeOffset at, WebhookEventStatus status = WebhookEventStatus.Processed)
        {
            var id = Id("evt");
            return new WebhookEvent
            {
                StripeEventId = id, Type = type,
                Payload = "{\"id\":\"" + id + "\",\"type\":\"" + type + "\",\"data\":{\"object\":{\"id\":\"" + objectId + "\"}}}",
                Status = status, Attempts = status == WebhookEventStatus.Ignored ? 0 : 1,
                StripeCreatedAt = at, ReceivedAt = at.AddSeconds(1), ProcessedAt = at.AddSeconds(2),
            };
        }
    }
}
