const TOKEN_KEY = 'paymenthub.token'

export const tokenStore = {
  get: () => localStorage.getItem(TOKEN_KEY),
  set: (token: string) => localStorage.setItem(TOKEN_KEY, token),
  clear: () => localStorage.removeItem(TOKEN_KEY),
}

export class ApiError extends Error {
  status: number
  constructor(status: number, message: string) {
    super(message)
    this.status = status
  }
}

type Options = {
  method?: string
  body?: unknown
  /** Sent as the Idempotency-Key header. Reuse the same key when retrying the same action. */
  idempotencyKey?: string
  query?: Record<string, string | number | undefined | null>
}

// Empty in development (Vite proxies /api). In production it is the API's origin, e.g. https://paymenthub-api.onrender.com
const API_ORIGIN = (import.meta.env.VITE_API_URL ?? '').replace(/\/+$/, '')

function buildUrl(path: string, query?: Options['query']) {
  const params = new URLSearchParams()
  for (const [key, value] of Object.entries(query ?? {})) {
    if (value !== undefined && value !== null && value !== '') params.set(key, String(value))
  }
  const qs = params.toString()
  return `${API_ORIGIN}/api${path}${qs ? `?${qs}` : ''}`
}

async function send(path: string, { method = 'GET', body, idempotencyKey, query }: Options = {}) {
  const headers: Record<string, string> = {}
  const token = tokenStore.get()
  if (token) headers.Authorization = `Bearer ${token}`
  if (body !== undefined) headers['Content-Type'] = 'application/json'
  if (idempotencyKey) headers['Idempotency-Key'] = idempotencyKey

  const response = await fetch(buildUrl(path, query), {
    method,
    headers,
    body: body === undefined ? undefined : JSON.stringify(body),
  })

  if (!response.ok) {
    if (response.status === 401 && token) {
      tokenStore.clear()
      window.location.assign('/login')
    }
    // The API returns RFC 7807 problem details; "title" carries the human-readable message.
    const problem = await response.json().catch(() => null)
    const validation = problem?.errors ? Object.values(problem.errors).flat().join(' ') : null
    throw new ApiError(response.status, validation || problem?.title || `Request failed (${response.status})`)
  }
  return response
}

export async function api<T>(path: string, options?: Options): Promise<T> {
  const response = await send(path, options)
  if (response.status === 204 || response.status === 202) return undefined as T
  return (await response.json()) as T
}

/** Downloads a file from an authenticated endpoint. */
export async function download(path: string, query: Options['query'], filename: string) {
  const response = await send(path, { query })
  const url = URL.createObjectURL(await response.blob())
  const link = document.createElement('a')
  link.href = url
  link.download = filename
  link.click()
  URL.revokeObjectURL(url)
}

export const newIdempotencyKey = () => crypto.randomUUID()

// ---- Types mirrored from the API ----------------------------------------------------------

export type Role = 'Customer' | 'Admin'
export type User = { id: string; email: string; fullName: string; role: Role }
export type AuthResponse = { token: string; user: User }

export type Interval = 'Month' | 'Year'
export type Price = { id: string; amount: number; currency: string; interval: Interval; purchasable: boolean }
export type Plan = { id: string; key: string; name: string; description: string; features: string[]; prices: Price[] }
export type AppConfig = { stripePublishableKey: string; trialDays: number; paymentsEnabled: boolean }

export type SubscriptionStatus =
  | 'Incomplete' | 'IncompleteExpired' | 'Trialing' | 'Active' | 'PastDue' | 'Canceled' | 'Unpaid' | 'Paused'

export type Subscription = {
  id: string
  status: SubscriptionStatus
  planKey: string
  planName: string
  priceId: string
  amount: number
  currency: string
  interval: Interval
  currentPeriodStart: string
  currentPeriodEnd: string
  cancelAtPeriodEnd: boolean
  trialEnd: string | null
  canceledAt: string | null
  defaultPaymentMethodId: string | null
}

export type CheckoutResult = { subscriptionId: string; status: string; clientSecret: string | null; intentType: 'payment' | 'setup' }
export type InvoiceLine = { description: string; amount: number; quantity: number }
export type ProrationPreview = { amountDueNow: number; newRecurringAmount: number; currency: string; nextChargeAt: string | null; lines: InvoiceLine[] }
export type PaymentMethod = { id: string; brand: string; last4: string; expMonth: number; expYear: number; isDefault: boolean }

export type PaymentStatus = 'Processing' | 'RequiresAction' | 'Succeeded' | 'Failed' | 'Canceled' | 'PartiallyRefunded' | 'Refunded'
export type Payment = {
  id: string
  createdAt: string
  amount: number
  amountRefunded: number
  currency: string
  status: PaymentStatus
  description: string | null
  cardBrand: string | null
  cardLast4: string | null
  failureMessage: string | null
  type: 'subscription' | 'one-time'
  invoiceId: string | null
  invoiceNumber: string | null
}
export type Invoice = {
  id: string
  number: string | null
  status: string
  amountDue: number
  amountPaid: number
  subtotal: number
  total: number
  currency: string
  periodStart: string
  periodEnd: string
  createdAt: string
  paidAt: string | null
  hostedInvoiceUrl: string | null
  invoicePdfUrl: string | null
  lines: InvoiceLine[]
}
export type Paged<T> = { items: T[]; total: number; page: number; pageSize: number }

export type Kpi = { value: number; previous: number; changePercent: number | null }
export type DashboardMetrics = {
  currency: string
  rangeDays: number
  mrr: Kpi
  arr: Kpi
  activeSubscriptions: Kpi
  activeTrials: Kpi
  newCustomers: Kpi
  netRevenue: Kpi
  failedPayments: Kpi
  churnRate: Kpi
  renewalRate: Kpi
  mrrSeries: { date: string; mrr: number }[]
  mrrByPlan: { plan: string; mrr: number; subscribers: number }[]
  subscriptionRevenue: number
  oneTimeRevenue: number
}
export type Subscriber = {
  subscriptionId: string
  userId: string
  customerName: string
  customerEmail: string
  planKey: string
  planName: string
  amount: number
  currency: string
  interval: Interval
  status: SubscriptionStatus
  cardBrand: string | null
  cardLast4: string | null
  nextInvoiceOn: string | null
  startedAt: string
  currentPeriodEnd: string
  cancelAtPeriodEnd: boolean
}
export type AdminPayment = { payment: Payment; userId: string; customerName: string; customerEmail: string; stripePaymentIntentId: string }
export type WebhookStatus = 'Pending' | 'Processing' | 'Processed' | 'Ignored' | 'Failed' | 'DeadLetter'
export type WebhookEvent = {
  id: string
  stripeEventId: string
  type: string
  status: WebhookStatus
  attempts: number
  lastError: string | null
  stripeCreatedAt: string
  receivedAt: string
  processedAt: string | null
  nextAttemptAt: string | null
}
export type WebhookEventDetail = { event: WebhookEvent; payload: string }
