# PaymentHub — Payment & Subscription Management System

A subscription billing system built on Stripe: checkout, plan changes, cancellations, payment history,
reliable webhook processing, end-to-end idempotency, and an admin revenue dashboard.

**Stack:** ASP.NET Core 10 · React 19 + TypeScript · PostgreSQL · Stripe (test mode)

The full specification is in [PROJECT_SPEC.md](PROJECT_SPEC.md).

## Live demo

| | |
|---|---|
| App (Vercel) | <https://payment-subscription-system.vercel.app> |
| API (Render) | <https://paymenthub-api.onrender.com> — health check at [`/health`](https://paymenthub-api.onrender.com/health), plans at [`/api/plans`](https://paymenthub-api.onrender.com/api/plans) |

The API is on a free instance, so the first request after a quiet spell can take up to a minute.

## Screenshots

The admin screens below show the demo data set (`Demo:SeedData=true`), not real customers.

| | |
|---|---|
| ![Admin dashboard](docs/screenshots/admin-dashboard.jpg) Revenue dashboard | ![Dashboard charts](docs/screenshots/admin-dashboard-charts.jpg) MRR by plan and revenue breakdown |
| ![Subscribers](docs/screenshots/admin-subscribers.jpg) Subscribers | ![Payments](docs/screenshots/admin-payments.jpg) Payments, failures and refunds |
| ![Webhooks](docs/screenshots/admin-webhooks.jpg) Webhook inbox with failed and dead-letter events | ![Dashboard, dark theme](docs/screenshots/admin-dashboard-dark.jpg) Dark theme |
| ![Pricing](docs/screenshots/pricing.jpg) Pricing | |

## How it avoids double-charging

| Risk | Defence | Where |
|---|---|---|
| Client retries a request (double-click, timeout) | `Idempotency-Key` header; the first response is stored and replayed. A unique index on `(scope, key)` makes concurrent duplicates execute once. | `IdempotentAttribute.cs` |
| Our call to Stripe is retried | Every mutating Stripe call carries a key derived from the client's key, so Stripe replays instead of repeating. | `SubscriptionService.cs`, `StripePaymentGateway.cs` |
| Stripe delivers a webhook twice | Inbox table with a unique index on the Stripe event id. | `Webhooks.cs` (`WebhookInbox`) |
| Webhooks arrive out of order | Handlers use the event only to learn *which* object changed, then re-read its current state from Stripe and upsert. | `BillingSync.cs` |
| A handler fails | Retry with exponential backoff, dead-letter after N attempts, manual replay from the admin UI. | `Webhooks.cs` (`WebhookProcessor`) |
| Two workers pick up the same event | Atomic claim via a conditional `UPDATE`. | `WebhookProcessor.ProcessAsync` |

## Running it

Prerequisites: .NET 10 SDK, Node 20+, Docker, a Stripe account (test mode), and the
[Stripe CLI](https://docs.stripe.com/stripe-cli) for forwarding webhooks.

```bash
# 1. Database
docker compose up -d db

# 2. Stripe test keys (stored outside the repo by user-secrets)
cd backend/src/PaymentHub.Api
dotnet user-secrets init
dotnet user-secrets set "Stripe:SecretKey" "sk_test_..."
dotnet user-secrets set "Stripe:PublishableKey" "pk_test_..."

# 3. Forward webhooks; copy the whsec_... it prints
stripe listen --forward-to localhost:5208/api/webhooks/stripe
dotnet user-secrets set "Stripe:WebhookSecret" "whsec_..."

# 4. API  (applies migrations, seeds plans + admin, creates the products/prices in Stripe)
dotnet run

# 5. Frontend, in another terminal
cd frontend
npm install
npm run dev        # http://localhost:5173
```

- Admin sign-in (development only): `admin@paymenthub.local` / `Admin123!`
- Test card: `4242 4242 4242 4242`, any future expiry, any CVC. Declined: `4000 0000 0000 0002`. 3-D Secure: `4000 0025 0000 3155`.
- Without Stripe keys the API still starts; plans are listed but checkout is disabled.

## Deploying

The API and database run on Render (`render.yaml`); the frontend runs on Vercel (`frontend/vercel.json`).

1. **Render** — open <https://render.com/deploy?repo=https://github.com/akib1050/payment-subscription-system>.
   Enter an admin email and password and your Stripe test keys when prompted; leave
   `Stripe__WebhookSecret` for step 4. Note the service URL, e.g. `https://paymenthub-api.onrender.com`.
2. **Vercel** — import the repository, set **Root Directory** to `frontend`, and add the environment
   variable `VITE_API_URL` with the Render URL from step 1. Deploy.
3. **CORS** — set `Cors__Origins__0` in `render.yaml` to the Vercel site's origin (no trailing slash).
4. **Stripe webhook** — in the Stripe dashboard (test mode) add the endpoint
   `https://<render-url>/api/webhooks/stripe` for the `customer.subscription.*`, `invoice.*`,
   `payment_intent.*`, `charge.refunded` and `checkout.session.completed` events, then copy its signing
   secret into `Stripe__WebhookSecret` in Render.

On Render's free plan the API sleeps when idle, so the first request after a pause is slow, and the
webhook worker only runs while the service is awake (Stripe retries deliveries that time out).

## Tests

```bash
dotnet test
```

The suite runs against SQLite and an in-memory fake of the payment gateway, so it needs neither Docker
nor Stripe. It covers duplicate and out-of-order webhooks, retry/dead-letter/replay, idempotent replay,
key conflicts, concurrent requests with one key, and the subscription and metrics rules.

## Layout

```
backend/src/PaymentHub.Domain          entities and enums
backend/src/PaymentHub.Application     use cases, IPaymentGateway, webhook inbox/processor, metrics
backend/src/PaymentHub.Infrastructure  EF Core + PostgreSQL, Stripe gateway, background workers
backend/src/PaymentHub.Api             controllers, JWT auth, idempotency filter
backend/tests/PaymentHub.Tests         unit + API tests
frontend/                              React app: pricing, checkout, account, admin
```
