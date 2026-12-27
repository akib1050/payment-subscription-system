using System.Net;
using Microsoft.Extensions.Options;
using PaymentHub.Application;
using PaymentHub.Domain;
using Stripe;
using Subscription = Stripe.Subscription;
using Invoice = Stripe.Invoice;
using Refund = Stripe.Refund;
using Price = Stripe.Price;
using SubscriptionService = Stripe.SubscriptionService;

namespace PaymentHub.Infrastructure;

public class StripeOptions
{
    public const string Section = "Stripe";
    public string SecretKey { get; set; } = "";
    public string PublishableKey { get; set; } = "";
    public string WebhookSecret { get; set; } = "";
}

public class StripePaymentGateway : IPaymentGateway
{
    private readonly StripeOptions _options;
    private readonly StripeClient? _client;

    public StripePaymentGateway(IOptions<StripeOptions> options)
    {
        _options = options.Value;
        if (IsConfigured) _client = new StripeClient(_options.SecretKey);
    }

    public bool IsConfigured => _options.SecretKey.StartsWith("sk_") || _options.SecretKey.StartsWith("rk_");

    private StripeClient Client => _client ?? throw new AppException(503, "Stripe is not configured. Set Stripe:SecretKey.");

    private static RequestOptions Key(string idempotencyKey) => new() { IdempotencyKey = idempotencyKey };

    public bool VerifyWebhookSignature(string payload, string signatureHeader)
    {
        if (string.IsNullOrEmpty(_options.WebhookSecret)) return false;
        try
        {
            EventUtility.ValidateSignature(payload, signatureHeader, _options.WebhookSecret);
            return true;
        }
        catch (StripeException)
        {
            return false;
        }
    }

    // ---- Catalog ---------------------------------------------------------------------------

    public Task<CatalogPrice> EnsurePriceAsync(EnsurePriceRequest r, CancellationToken ct) => Run(async () =>
    {
        var prices = new PriceService(Client);
        var existing = (await prices.ListAsync(new PriceListOptions { LookupKeys = [r.LookupKey], Active = true, Limit = 1 }, cancellationToken: ct)).Data.FirstOrDefault();
        var interval = r.Interval == BillingInterval.Year ? "year" : "month";
        if (existing is not null && existing.UnitAmount == r.Amount && existing.Currency == r.Currency && existing.Recurring?.Interval == interval)
            return new CatalogPrice(existing.ProductId, existing.Id);

        var products = new ProductService(Client);
        var productId = $"paymenthub_{r.PlanKey}";
        try
        {
            await products.GetAsync(productId, cancellationToken: ct);
        }
        catch (StripeException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
        {
            await products.CreateAsync(new ProductCreateOptions { Id = productId, Name = r.PlanName, Description = NullIfEmpty(r.Description) }, cancellationToken: ct);
        }

        // Prices are immutable in Stripe: a changed amount means a new price that takes over the lookup key.
        var created = await prices.CreateAsync(new PriceCreateOptions
        {
            Product = productId,
            UnitAmount = r.Amount,
            Currency = r.Currency,
            Recurring = new PriceRecurringOptions { Interval = interval },
            LookupKey = r.LookupKey,
            TransferLookupKey = true,
        }, cancellationToken: ct);
        return new CatalogPrice(productId, created.Id);
    });

    // ---- Customers & payment methods -------------------------------------------------------

    public Task<string> CreateCustomerAsync(Guid userId, string email, string name, string idempotencyKey, CancellationToken ct) => Run(async () =>
    {
        var customer = await new CustomerService(Client).CreateAsync(new CustomerCreateOptions
        {
            Email = email,
            Name = name,
            Metadata = new Dictionary<string, string> { ["user_id"] = userId.ToString() },
        }, Key(idempotencyKey), ct);
        return customer.Id;
    });

    public Task<string> CreateSetupIntentAsync(string customerId, string idempotencyKey, CancellationToken ct) => Run(async () =>
    {
        var intent = await new SetupIntentService(Client).CreateAsync(new SetupIntentCreateOptions
        {
            Customer = customerId,
            AutomaticPaymentMethods = new SetupIntentAutomaticPaymentMethodsOptions { Enabled = true },
        }, Key(idempotencyKey), ct);
        return intent.ClientSecret;
    });

    public Task<IReadOnlyList<PaymentMethodSummary>> ListPaymentMethodsAsync(string customerId, CancellationToken ct) => Run<IReadOnlyList<PaymentMethodSummary>>(async () =>
    {
        var customer = await new CustomerService(Client).GetAsync(customerId, cancellationToken: ct);
        var defaultId = customer.InvoiceSettings?.DefaultPaymentMethodId;
        var methods = await new PaymentMethodService(Client).ListAsync(new PaymentMethodListOptions { Customer = customerId, Type = "card", Limit = 20 }, cancellationToken: ct);
        return methods.Data.Where(m => m.Card is not null)
            .Select(m => new PaymentMethodSummary(m.Id, m.Card.Brand, m.Card.Last4, m.Card.ExpMonth, m.Card.ExpYear, m.Id == defaultId))
            .ToList();
    });

    public Task SetDefaultPaymentMethodAsync(string customerId, string paymentMethodId, string? subscriptionId, CancellationToken ct) => Run(async () =>
    {
        await RequireOwnedAsync(customerId, paymentMethodId, ct);
        await new CustomerService(Client).UpdateAsync(customerId, new CustomerUpdateOptions
        {
            InvoiceSettings = new CustomerInvoiceSettingsOptions { DefaultPaymentMethod = paymentMethodId },
        }, cancellationToken: ct);
        if (subscriptionId is not null)
            await new SubscriptionService(Client).UpdateAsync(subscriptionId, new SubscriptionUpdateOptions { DefaultPaymentMethod = paymentMethodId }, cancellationToken: ct);
        return true;
    });

    public Task DetachPaymentMethodAsync(string customerId, string paymentMethodId, CancellationToken ct) => Run(async () =>
    {
        await RequireOwnedAsync(customerId, paymentMethodId, ct);
        await new PaymentMethodService(Client).DetachAsync(paymentMethodId, cancellationToken: ct);
        return true;
    });

    private async Task RequireOwnedAsync(string customerId, string paymentMethodId, CancellationToken ct)
    {
        var method = await new PaymentMethodService(Client).GetAsync(paymentMethodId, cancellationToken: ct);
        if (method.CustomerId != customerId) throw AppException.NotFound("Payment method not found.");
    }

    // ---- Subscriptions ---------------------------------------------------------------------

    public Task<CreateSubscriptionResult> CreateSubscriptionAsync(CreateSubscriptionRequest r, string idempotencyKey, CancellationToken ct) => Run(async () =>
    {
        var options = new SubscriptionCreateOptions
        {
            Customer = r.CustomerId,
            Items = [new SubscriptionItemOptions { Price = r.PriceId }],
            // Create the subscription unpaid; the browser confirms the first payment with the Payment Element.
            PaymentBehavior = "default_incomplete",
            PaymentSettings = new SubscriptionPaymentSettingsOptions { SaveDefaultPaymentMethod = "on_subscription" },
            TrialPeriodDays = r.TrialDays > 0 ? r.TrialDays : null,
            Metadata = new Dictionary<string, string> { ["user_id"] = r.UserId.ToString() },
            Expand = ["latest_invoice.confirmation_secret", "pending_setup_intent"],
        };

        if (!string.IsNullOrWhiteSpace(r.PromoCode))
        {
            var promo = (await new PromotionCodeService(Client).ListAsync(
                new PromotionCodeListOptions { Code = r.PromoCode.Trim(), Active = true, Limit = 1 }, cancellationToken: ct)).Data.FirstOrDefault()
                ?? throw AppException.BadRequest("That promo code is not valid.");
            options.Discounts = [new SubscriptionDiscountOptions { PromotionCode = promo.Id }];
        }

        var sub = await new SubscriptionService(Client).CreateAsync(options, Key(idempotencyKey), ct);
        return sub.PendingSetupIntent?.ClientSecret is { } setupSecret
            ? new CreateSubscriptionResult(Map(sub), setupSecret, "setup")
            : new CreateSubscriptionResult(Map(sub), sub.LatestInvoice?.ConfirmationSecret?.ClientSecret, "payment");
    });

    public Task<SubscriptionSnapshot?> GetSubscriptionAsync(string subscriptionId, CancellationToken ct) => Run(async () =>
    {
        try
        {
            return Map(await new SubscriptionService(Client).GetAsync(subscriptionId, cancellationToken: ct));
        }
        catch (StripeException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return (SubscriptionSnapshot?)null;
        }
    });

    public Task<SubscriptionSnapshot> ChangePriceAsync(string subscriptionId, string newPriceId, string idempotencyKey, CancellationToken ct) => Run(async () =>
    {
        var service = new SubscriptionService(Client);
        var current = await service.GetAsync(subscriptionId, cancellationToken: ct);
        var updated = await service.UpdateAsync(subscriptionId, new SubscriptionUpdateOptions
        {
            Items = [new SubscriptionItemOptions { Id = current.Items.Data[0].Id, Price = newPriceId }],
            // Charge the prorated difference now; reject the change if that payment fails.
            ProrationBehavior = "always_invoice",
            PaymentBehavior = "error_if_incomplete",
        }, Key(idempotencyKey), ct);
        return Map(updated);
    });

    public Task<ProrationPreview> PreviewPriceChangeAsync(string customerId, string subscriptionId, string newPriceId, CancellationToken ct) => Run(async () =>
    {
        var current = await new SubscriptionService(Client).GetAsync(subscriptionId, cancellationToken: ct);
        var item = current.Items.Data[0];
        var newPrice = await new PriceService(Client).GetAsync(newPriceId, cancellationToken: ct);

        var preview = await new InvoiceService(Client).CreatePreviewAsync(new InvoiceCreatePreviewOptions
        {
            Customer = customerId,
            Subscription = subscriptionId,
            SubscriptionDetails = new InvoiceSubscriptionDetailsOptions
            {
                Items = [new InvoiceSubscriptionDetailsItemOptions { Id = item.Id, Price = newPriceId }],
                ProrationBehavior = "always_invoice",
            },
        }, cancellationToken: ct);

        // Switching interval restarts the billing cycle today; otherwise the renewal date is unchanged.
        var sameInterval = item.Price.Recurring?.Interval == newPrice.Recurring?.Interval;
        var next = sameInterval ? Utc(item.CurrentPeriodEnd)
            : newPrice.Recurring?.Interval == "year" ? DateTimeOffset.UtcNow.AddYears(1) : DateTimeOffset.UtcNow.AddMonths(1);

        return new ProrationPreview(preview.AmountDue, newPrice.UnitAmount ?? 0, preview.Currency, next, MapLines(preview));
    });

    public Task<SubscriptionSnapshot> SetCancelAtPeriodEndAsync(string subscriptionId, bool cancel, string idempotencyKey, CancellationToken ct) => Run(async () =>
        Map(await new SubscriptionService(Client).UpdateAsync(subscriptionId,
            new SubscriptionUpdateOptions { CancelAtPeriodEnd = cancel }, Key(idempotencyKey), ct)));

    public Task<SubscriptionSnapshot> CancelNowAsync(string subscriptionId, string idempotencyKey, CancellationToken ct) => Run(async () =>
        Map(await new SubscriptionService(Client).CancelAsync(subscriptionId, new SubscriptionCancelOptions(), Key(idempotencyKey), ct)));

    // ---- Invoices, payments, refunds -------------------------------------------------------

    public Task<InvoiceSnapshot?> GetInvoiceAsync(string invoiceId, CancellationToken ct) => Run(async () =>
    {
        try
        {
            return Map(await new InvoiceService(Client).GetAsync(invoiceId, new InvoiceGetOptions { Expand = ["payments"] }, cancellationToken: ct));
        }
        catch (StripeException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return (InvoiceSnapshot?)null;
        }
    });

    public Task<InvoiceSnapshot> PayInvoiceAsync(string invoiceId, string idempotencyKey, CancellationToken ct) => Run(async () =>
        Map(await new InvoiceService(Client).PayAsync(invoiceId, new InvoicePayOptions { Expand = ["payments"] }, Key(idempotencyKey), ct)));

    public Task<PaymentSnapshot?> GetPaymentAsync(string paymentIntentId, CancellationToken ct) => Run(async () =>
    {
        PaymentIntent pi;
        try
        {
            pi = await new PaymentIntentService(Client).GetAsync(paymentIntentId, new PaymentIntentGetOptions { Expand = ["latest_charge"] }, cancellationToken: ct);
        }
        catch (StripeException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var charge = pi.LatestCharge;
        var card = charge?.PaymentMethodDetails?.Card;
        var status = pi.Status switch
        {
            "succeeded" => PaymentStatus.Succeeded,
            "processing" => PaymentStatus.Processing,
            "canceled" => PaymentStatus.Canceled,
            // Stripe returns to requires_payment_method after a decline; the error tells the two cases apart.
            "requires_payment_method" when pi.LastPaymentError is not null => PaymentStatus.Failed,
            _ => PaymentStatus.RequiresAction,
        };

        return (PaymentSnapshot?)new PaymentSnapshot(pi.Id, pi.CustomerId, charge?.Id, pi.Amount, charge?.AmountRefunded ?? 0,
            pi.Currency, status, pi.Description, card?.Brand, card?.Last4,
            pi.LastPaymentError?.Code ?? charge?.FailureCode, pi.LastPaymentError?.Message ?? charge?.FailureMessage, Utc(pi.Created));
    });

    public Task<IReadOnlyList<RefundSnapshot>> ListRefundsAsync(string paymentIntentId, CancellationToken ct) => Run<IReadOnlyList<RefundSnapshot>>(async () =>
        (await new RefundService(Client).ListAsync(new RefundListOptions { PaymentIntent = paymentIntentId, Limit = 100 }, cancellationToken: ct))
            .Data.Select(Map).ToList());

    public Task<RefundSnapshot> RefundAsync(string paymentIntentId, long? amount, string? reason, string idempotencyKey, CancellationToken ct) => Run(async () =>
    {
        // Stripe only accepts three reason codes; anything else is kept as a free-text note.
        var isCode = reason is "duplicate" or "fraudulent" or "requested_by_customer";
        return Map(await new RefundService(Client).CreateAsync(new RefundCreateOptions
        {
            PaymentIntent = paymentIntentId,
            Amount = amount,
            Reason = isCode ? reason : null,
            Metadata = isCode || string.IsNullOrWhiteSpace(reason) ? null : new Dictionary<string, string> { ["note"] = reason },
        }, Key(idempotencyKey), ct));
    });

    // ---- Mapping ---------------------------------------------------------------------------

    private static SubscriptionSnapshot Map(Subscription s)
    {
        var item = s.Items.Data[0];
        return new SubscriptionSnapshot(s.Id, s.CustomerId, item.Price.Id, MapStatus(s.Status),
            Utc(item.CurrentPeriodStart), Utc(item.CurrentPeriodEnd), s.CancelAtPeriodEnd,
            Utc(s.TrialEnd), Utc(s.CanceledAt), Utc(s.EndedAt), s.DefaultPaymentMethodId, s.LatestInvoiceId, Utc(s.Created));
    }

    private static SubscriptionStatus MapStatus(string status) => status switch
    {
        "incomplete" => SubscriptionStatus.Incomplete,
        "incomplete_expired" => SubscriptionStatus.IncompleteExpired,
        "trialing" => SubscriptionStatus.Trialing,
        "active" => SubscriptionStatus.Active,
        "past_due" => SubscriptionStatus.PastDue,
        "canceled" => SubscriptionStatus.Canceled,
        "unpaid" => SubscriptionStatus.Unpaid,
        "paused" => SubscriptionStatus.Paused,
        _ => throw new InvalidOperationException($"Unknown subscription status '{status}'."),
    };

    private static InvoiceSnapshot Map(Invoice i)
    {
        var status = i.Status switch
        {
            "open" => InvoiceStatus.Open,
            "paid" => InvoiceStatus.Paid,
            "uncollectible" => InvoiceStatus.Uncollectible,
            "void" => InvoiceStatus.Void,
            _ => InvoiceStatus.Draft,
        };
        var paymentIntentId = i.Payments?.Data
            .OrderByDescending(p => p.Created)
            .Select(p => p.Payment?.PaymentIntentId)
            .FirstOrDefault(id => id is not null);

        return new InvoiceSnapshot(i.Id, i.CustomerId, i.Parent?.SubscriptionDetails?.SubscriptionId, i.Number, status,
            i.AmountDue, i.AmountPaid, i.Subtotal, i.Total, i.Currency, i.BillingReason,
            Utc(i.PeriodStart), Utc(i.PeriodEnd), i.HostedInvoiceUrl, i.InvoicePdf, paymentIntentId,
            Utc(i.Created), Utc(i.StatusTransitions?.PaidAt), MapLines(i));
    }

    private static List<InvoiceLineSnapshot> MapLines(Invoice i) =>
        i.Lines?.Data.Select(l => new InvoiceLineSnapshot(l.Description ?? "", l.Amount, l.Quantity ?? 1)).ToList() ?? [];

    private static RefundSnapshot Map(Refund r) => new(r.Id, r.PaymentIntentId, r.Amount, r.Reason, r.Status switch
    {
        "succeeded" => RefundStatus.Succeeded,
        "failed" => RefundStatus.Failed,
        "canceled" => RefundStatus.Canceled,
        _ => RefundStatus.Pending,
    }, Utc(r.Created));

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    private static DateTimeOffset? Utc(DateTime? value) => value is null ? null : Utc(value.Value);
    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>Translates provider errors into application errors with a sensible HTTP status.</summary>
    private static async Task<T> Run<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (StripeException ex)
        {
            var message = ex.StripeError?.Message ?? ex.Message;
            throw ex.StripeError?.Type switch
            {
                "card_error" => new AppException(402, message),
                "invalid_request_error" => new AppException(400, message),
                "idempotency_error" => new AppException(409, message),
                _ => new AppException(502, "The payment provider returned an error. Please try again."),
            };
        }
    }
}
