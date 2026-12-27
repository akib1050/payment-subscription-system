# Payment & Subscription Management System

A standalone portfolio project demonstrating real-world payment integration: Stripe checkout, recurring billing, reliable webhook processing, and an admin revenue dashboard.

**Tech stack:** ASP.NET Core · React · PostgreSQL · Stripe

**Target clients:** SaaS businesses, subscription platforms, fintech-related web applications.

**Why this project:** It showcases professional payment-systems experience — the hard parts (idempotency, webhook reliability, state reconciliation) that most demo projects skip.

---

## 1. Goals

- Show an end-to-end subscription lifecycle: sign up → checkout → renew → upgrade/downgrade → cancel → failed-payment recovery.
- Prove correctness under failure: duplicate webhooks, retried requests, out-of-order events, and network timeouts must never double-charge or corrupt state.
- Present a polished, client-ready UI for both the customer and the admin side.
- Be runnable by a reviewer in minutes (Docker Compose + Stripe test mode + seed data).

### Non-goals

- Real money handling (Stripe **test mode** only).
- Multi-gateway support (PayPal, crypto, etc.) — design the abstraction, implement Stripe only.
- Tax engine, multi-currency pricing, or invoicing compliance per country.

---

## 2. Features

### 2.1 Stripe Checkout

- Plan selection: **Starter / Pro / Enterprise** with a **Monthly / Yearly** toggle and a "save X%" badge on yearly.
- Split checkout layout: order summary on one side, payment form on the other.
- Payment form uses the **Stripe Payment Element** (card data never touches our server — PCI SAQ A).
- Order summary: plan name, billing interval, subtotal, discount, tax, **total due today**, and next charge date.
- Promo code support (Stripe Coupons / Promotion Codes).
- Optional free trial ("Try 7 days free — you will be charged $X on <date>").
- Saved payment methods: pick an existing card or add a new one.
- 3D Secure / SCA handled through the Stripe confirmation flow.
- Success, failure, and "processing" result pages; the final state is confirmed by webhook, not by the redirect.

### 2.2 Subscription Management (customer portal)

- View current plan, status, renewal date, and next invoice amount.
- Upgrade / downgrade with proration preview before confirming.
- Switch billing interval (monthly ↔ yearly).
- Cancel at period end, and resume before the period ends.
- Update default payment method; remove old cards.
- Status model: `trialing`, `active`, `past_due`, `canceled`, `incomplete`, `unpaid`.

### 2.3 Payment History

- Paginated list of invoices and charges: date, description, amount, method (brand + last 4), status.
- Filters: status (succeeded / failed / refunded), date range, type (subscription / one-time).
- Invoice detail view with line items and a link to the Stripe-hosted invoice PDF.
- Export to CSV.

### 2.4 Webhook Processing

- Single endpoint `POST /api/webhooks/stripe` with **signature verification**.
- Persist every event first (inbox pattern), respond `200` quickly, process asynchronously in a background worker.
- Events handled:
  - `checkout.session.completed`
  - `customer.subscription.created` / `updated` / `deleted`
  - `invoice.paid` / `invoice.payment_failed`
  - `payment_intent.succeeded` / `payment_intent.payment_failed`
  - `charge.refunded`
  - `customer.subscription.trial_will_end`
- Deduplication by Stripe event ID (unique constraint).
- Out-of-order safety: handlers re-fetch the current object from Stripe or compare event timestamps rather than trusting payload order.
- Retry with backoff for failed processing; dead-letter status after N attempts.
- Admin webhook log: event type, status, attempts, error, payload viewer, and a manual **replay** button.

### 2.5 Idempotency

- **Outbound (us → Stripe):** every mutating Stripe API call sends an `Idempotency-Key` derived from the business operation.
- **Inbound (client → our API):** mutating endpoints accept an `Idempotency-Key` header; the key, request hash, and response are stored so a retry returns the original response instead of re-executing.
- **Webhooks:** processed-event table guarantees each event is applied exactly once.
- Same key with a different request body → `422` conflict.
- Keys expire after 24 hours (cleanup job).

### 2.6 Admin Payment Dashboard

- **KPI tiles** with trend vs. previous period and sparklines: MRR, ARR, Active Subscriptions, Active Trials, New Customers, Net Revenue, Failed Payments, Churn Rate, Renewal Rate.
- **MRR growth** line chart with date-range picker and "compare to previous period".
- **Revenue breakdown** donut (subscriptions vs. one-time) and **MRR by plan** bars.
- **Subscribers table:** customer, plan, payment method, next invoice date, started, renewal date, status badge; search and filter chips (plan, currency, payment method).
- **Payments table:** tabs for All / Subscriptions / One-time, status filter, search by ID / customer / amount, CSV export.
- **Plan overview cards:** price, active subscriber count, and MRR per plan.
- **Recent invoices** list with status badges.
- Admin actions: refund (full / partial), cancel subscription, retry failed invoice.
- Light and dark theme.

---

## 3. Architecture

```
React SPA (Vite + TypeScript)
        │  REST / JSON
        ▼
ASP.NET Core Web API ──────────► Stripe API
        │        ▲
        │        └── Stripe Webhooks (signed)
        ▼
   PostgreSQL  ◄── Background worker (webhook inbox, retries, cleanup)
```

### Backend (ASP.NET Core)

- Clean Architecture: `Api` → `Application` → `Domain` ← `Infrastructure`.
- EF Core + Npgsql, migrations, optimistic concurrency on subscription rows.
- `Stripe.net` SDK behind an `IPaymentGateway` interface (keeps the door open for other gateways).
- Hosted `BackgroundService` for webhook processing and scheduled cleanup.
- JWT authentication with `Customer` and `Admin` roles.
- Serilog structured logging, correlation IDs, health checks, Swagger/OpenAPI.
- Money stored as integer minor units (cents) + currency code — never floating point.

### Frontend (React)

- Vite, TypeScript, React Router, TanStack Query, Tailwind CSS.
- `@stripe/react-stripe-js` for the Payment Element.
- Recharts for dashboard charts.
- Two areas: **customer app** (pricing, checkout, account) and **admin app** (dashboard, subscribers, payments, webhooks).

### Database (PostgreSQL) — core tables

| Table | Purpose |
|---|---|
| `users` | Accounts, role, Stripe customer ID |
| `plans` | Plan name, features, Stripe product ID |
| `prices` | Amount, currency, interval, Stripe price ID |
| `subscriptions` | Status, current period, cancel-at-period-end, Stripe subscription ID |
| `invoices` | Amount due/paid, status, period, hosted invoice URL |
| `payments` | Charge / payment intent, amount, status, method summary, failure reason |
| `refunds` | Amount, reason, status |
| `webhook_events` | Stripe event ID (unique), type, payload, status, attempts, error |
| `idempotency_keys` | Key, request hash, stored response, expiry |
| `audit_logs` | Admin actions (who, what, when) |

---

## 4. API Sketch

| Method | Endpoint | Description |
|---|---|---|
| `GET` | `/api/plans` | List plans and prices |
| `POST` | `/api/checkout/session` | Create a checkout / subscription intent *(idempotent)* |
| `GET` | `/api/subscriptions/me` | Current subscription |
| `POST` | `/api/subscriptions/me/change-plan` | Upgrade / downgrade *(idempotent)* |
| `GET` | `/api/subscriptions/me/proration-preview` | Preview cost of a plan change |
| `POST` | `/api/subscriptions/me/cancel` | Cancel at period end |
| `POST` | `/api/subscriptions/me/resume` | Undo a pending cancel |
| `GET` | `/api/payment-methods` | Saved cards |
| `GET` | `/api/payments` | Payment history (paged, filterable) |
| `GET` | `/api/invoices/{id}` | Invoice detail |
| `POST` | `/api/webhooks/stripe` | Stripe webhook receiver |
| `GET` | `/api/admin/metrics` | KPI and chart data |
| `GET` | `/api/admin/subscribers` | Subscribers table |
| `GET` | `/api/admin/payments` | All payments |
| `POST` | `/api/admin/payments/{id}/refund` | Refund *(idempotent)* |
| `GET` | `/api/admin/webhooks` | Webhook event log |
| `POST` | `/api/admin/webhooks/{id}/replay` | Reprocess an event |

---

## 5. UI Design Direction

Based on the collected reference screenshots (Stripe dashboard, subscriber/billing admin panels, and several split-layout checkout pages).

### Checkout

- Two-column layout: **order summary** (plan, interval toggle, price breakdown, total) and **payment details**.
- Monthly / Yearly segmented toggle with a discount badge.
- "What's included" feature checklist next to the summary.
- Saved cards as selectable radio rows; "Add a new card" expands the form.
- One clear primary button ("Subscribe" / "Start trial" / "Confirm payment") with a small security note beneath it.
- Terms and auto-renewal consent line above or below the button.
- Fully responsive — single column on mobile, summary collapses on top.

### Admin

- Left sidebar navigation: Dashboard, Subscribers, Payments, Plans, Webhooks, Settings.
- Top row of KPI cards with delta badges (green up / red down) and sparklines.
- Large MRR growth chart as the page centerpiece.
- Dense, scannable tables: avatar + name + email, card brand icon + last 4, colored status pills (`Active`, `Past due`, `Failed`, `Canceled`).
- Filter chips above tables, search box, and a row-level actions menu.
- Clean neutral palette with one accent color; light and dark mode.

---

## 6. Milestones

1. **Foundation** — solution structure, Docker Compose (API + Postgres), auth, EF migrations, plan seeding synced with Stripe products/prices.
2. **Checkout** — pricing page, Payment Element checkout, subscription creation, result pages.
3. **Webhooks & idempotency** — inbox table, signature verification, background processor, idempotency middleware, tests for duplicates and out-of-order events.
4. **Customer portal** — subscription management, payment methods, payment history, invoices.
5. **Admin dashboard** — metrics queries, charts, subscribers and payments tables, refunds, webhook log with replay.
6. **Polish** — dark mode, responsive pass, seed/demo data, README with screenshots and architecture diagram, deployed demo.

---

## 7. Testing

- **Unit:** domain rules (status transitions, proration display, MRR calculation).
- **Integration:** API + real Postgres via Testcontainers; Stripe mocked at the gateway interface.
- **Webhook tests:** duplicate delivery, out-of-order delivery, invalid signature, handler failure + retry.
- **Idempotency tests:** same key replays the response; same key + different body is rejected; concurrent requests with one key execute once.
- **Manual / E2E:** Stripe CLI (`stripe listen`, `stripe trigger`) and test cards (success, decline, 3DS required, insufficient funds).

---

## 8. Portfolio Deliverables

- Public GitHub repo with a clear README, architecture diagram, and setup-in-5-minutes instructions.
- Live demo with test-mode Stripe keys and demo logins (customer + admin).
- Screenshots / short GIF of checkout, subscription change, and the admin dashboard.
- A short write-up: "How this system guarantees a customer is never double-charged" — covering idempotency keys, the webhook inbox, and reconciliation.
