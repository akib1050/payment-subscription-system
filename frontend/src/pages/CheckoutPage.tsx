import { Elements, PaymentElement, useElements, useStripe } from '@stripe/react-stripe-js'
import { loadStripe, type Stripe } from '@stripe/stripe-js'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useEffect, useMemo, useState, type FormEvent } from 'react'
import { Link, Navigate, useParams, useSearchParams } from 'react-router-dom'
import { Alert, Button, Card, Input, PageLoader, Spinner } from '../components/ui'
import { api, newIdempotencyKey, type CheckoutResult, type Plan, type Price, type Subscription } from '../lib/api'
import { date, intervalLabel, money } from '../lib/format'
import { useConfig, usePlans, useSubscription } from './PricingPage'

let stripePromise: Promise<Stripe | null> | null = null
export const getStripe = (publishableKey: string) => (stripePromise ??= loadStripe(publishableKey))

export const stripeAppearance = () => ({
  theme: document.documentElement.classList.contains('dark') ? ('night' as const) : ('stripe' as const),
  variables: { colorPrimary: '#4f46e5', borderRadius: '8px' },
})

function OrderSummary({ plan, price, trialDays }: { plan: Plan; price: Price; trialDays: number }) {
  const [now] = useState(() => Date.now())
  const trialEnds = new Date(now + trialDays * 86_400_000).toISOString()
  return (
    <Card className="p-6">
      <h2 className="text-sm font-medium text-slate-500">Order summary</h2>
      <div className="mt-4 flex items-baseline justify-between">
        <div>
          <p className="font-semibold">{plan.name} plan</p>
          <p className="text-sm text-slate-500">Billed {price.interval === 'Year' ? 'yearly' : 'monthly'}</p>
        </div>
        <p className="font-medium">{money(price.amount, price.currency)}<span className="text-sm text-slate-500"> / {intervalLabel(price.interval)}</span></p>
      </div>
      <ul className="mt-5 space-y-2 border-t border-slate-200 pt-5 text-sm dark:border-slate-800">
        {plan.features.map((feature) => (
          <li key={feature} className="flex gap-2"><span className="text-emerald-600" aria-hidden>✓</span>{feature}</li>
        ))}
      </ul>
      <dl className="mt-5 space-y-2 border-t border-slate-200 pt-5 text-sm dark:border-slate-800">
        <div className="flex justify-between"><dt className="text-slate-500">Subtotal</dt><dd>{money(price.amount, price.currency)}</dd></div>
        <div className="flex justify-between text-base font-semibold">
          <dt>Total due today</dt>
          <dd>{money(trialDays ? 0 : price.amount, price.currency)}</dd>
        </div>
        {trialDays > 0 && (
          <p className="text-slate-500">
            {trialDays}-day free trial. You will be charged {money(price.amount, price.currency)} on {date(trialEnds)} unless you cancel first.
          </p>
        )}
      </dl>
    </Card>
  )
}

function PaymentForm({ checkout, label }: { checkout: CheckoutResult; label: string }) {
  const stripe = useStripe()
  const elements = useElements()
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)

  const onSubmit = async (event: FormEvent) => {
    event.preventDefault()
    if (!stripe || !elements) return
    setBusy(true)
    setError(null)
    const confirmParams = { return_url: `${window.location.origin}/checkout/complete` }
    // A trial has nothing to pay today, so Stripe issues a SetupIntent to save the card instead.
    const result = checkout.intentType === 'setup'
      ? await stripe.confirmSetup({ elements, confirmParams })
      : await stripe.confirmPayment({ elements, confirmParams })
    // On success the browser is redirected; we only get here when something went wrong.
    setError(result.error.message ?? 'Payment could not be confirmed.')
    setBusy(false)
  }

  return (
    <form onSubmit={onSubmit} className="space-y-5">
      <PaymentElement />
      {error && <Alert>{error}</Alert>}
      <Button type="submit" busy={busy} disabled={!stripe} className="w-full py-2.5">{label}</Button>
      <p className="text-center text-xs text-slate-500">
        Payments are processed by Stripe. Card details never touch our servers. Your subscription renews automatically until cancelled.
      </p>
    </form>
  )
}

export function CheckoutPage() {
  const { priceId } = useParams()
  const plans = usePlans()
  const config = useConfig()
  const subscription = useSubscription()
  const [promo, setPromo] = useState('')

  // One key per distinct request: retrying the same checkout reuses it, changing the promo code does not.
  const idempotencyKey = useMemo(() => newIdempotencyKey(), [priceId, promo])

  const start = useMutation({
    mutationFn: () => api<CheckoutResult>('/checkout/session', {
      method: 'POST',
      body: { priceId, promoCode: promo.trim() || null },
      idempotencyKey,
    }),
  })

  if (plans.isLoading || config.isLoading || subscription.isLoading) return <PageLoader />
  if (subscription.data) return <Navigate to={`/account?change=${priceId}`} replace />

  const plan = plans.data?.find((p) => p.prices.some((x) => x.id === priceId))
  const price = plan?.prices.find((x) => x.id === priceId)
  if (!plan || !price) return <Alert>That plan does not exist. <Link to="/" className="underline">Back to pricing</Link></Alert>

  const trialDays = config.data?.trialDays ?? 0
  const checkout = start.data
  const usesTrial = checkout ? checkout.intentType === 'setup' : trialDays > 0

  return (
    <div className="mx-auto max-w-4xl">
      <Link to="/" className="text-sm text-slate-500 hover:text-slate-800 dark:hover:text-slate-200">← Back to pricing</Link>
      <h1 className="mt-2 mb-6 text-2xl font-semibold">Subscription checkout</h1>
      <div className="grid gap-6 md:grid-cols-[1fr_22rem]">
        <Card className="order-2 p-6 md:order-1">
          {!checkout ? (
            <div className="space-y-5">
              <h2 className="font-semibold">1. Review your order</h2>
              <Input label="Promo code (optional)" value={promo} onChange={(e) => setPromo(e.target.value)} placeholder="e.g. LAUNCH20" maxLength={64} />
              {start.error && <Alert>{start.error.message}</Alert>}
              <Button onClick={() => start.mutate()} busy={start.isPending} disabled={!config.data?.paymentsEnabled} className="w-full py-2.5">
                Continue to payment
              </Button>
              {!config.data?.paymentsEnabled && <Alert tone="info">Checkout is disabled until Stripe test keys are configured on the server.</Alert>}
            </div>
          ) : !checkout.clientSecret ? (
            <Alert tone="success">Nothing to pay right now. <Link to="/account" className="underline">Go to your account</Link></Alert>
          ) : (
            <div className="space-y-5">
              <h2 className="font-semibold">2. Payment details</h2>
              <Elements stripe={getStripe(config.data!.stripePublishableKey)} options={{ clientSecret: checkout.clientSecret, appearance: stripeAppearance() }}>
                <PaymentForm checkout={checkout} label={usesTrial ? 'Start free trial' : `Subscribe — ${money(price.amount, price.currency)}`} />
              </Elements>
            </div>
          )}
        </Card>
        <div className="order-1 md:order-2"><OrderSummary plan={plan} price={price} trialDays={usesTrial ? trialDays : 0} /></div>
      </div>
    </div>
  )
}

/**
 * Stripe redirects here after confirmation. The redirect alone is not proof of payment, so this
 * page waits for the server (updated by webhook) to report the subscription as live.
 */
export function CheckoutCompletePage() {
  const [params] = useSearchParams()
  const client = useQueryClient()
  const failed = params.get('redirect_status') === 'failed'
  const [timedOut, setTimedOut] = useState(false)
  useEffect(() => {
    const timer = setTimeout(() => setTimedOut(true), 30_000)
    return () => clearTimeout(timer)
  }, [])

  const subscription = useQuery({
    queryKey: ['subscription', 'confirming'],
    queryFn: async () => {
      const result = (await api<Subscription | undefined>('/subscriptions/me')) ?? null
      if (result) client.setQueryData(['subscription'], result)
      return result
    },
    enabled: !failed,
    refetchInterval: (query) => (query.state.data || timedOut ? false : 1500),
  })

  const done = subscription.data

  return (
    <div className="mx-auto max-w-md text-center">
      <Card className="p-8">
        {failed ? (
          <>
            <h1 className="text-xl font-semibold">Payment failed</h1>
            <p className="mt-2 text-sm text-slate-500">Your card was not charged. Please try again with a different payment method.</p>
            <Link to="/" className="mt-6 inline-block"><Button>Back to pricing</Button></Link>
          </>
        ) : done ? (
          <>
            <div className="mx-auto flex h-12 w-12 items-center justify-center rounded-full bg-emerald-100 text-xl text-emerald-700 dark:bg-emerald-950 dark:text-emerald-300">✓</div>
            <h1 className="mt-4 text-xl font-semibold">{done.status === 'Trialing' ? 'Your trial has started' : 'You are subscribed'}</h1>
            <p className="mt-2 text-sm text-slate-500">
              {done.planName} plan · {done.status === 'Trialing' ? `first charge on ${date(done.trialEnd)}` : `renews on ${date(done.currentPeriodEnd)}`}
            </p>
            <Link to="/account" className="mt-6 inline-block"><Button>Go to your account</Button></Link>
          </>
        ) : timedOut ? (
          <>
            <h1 className="text-xl font-semibold">Still processing</h1>
            <p className="mt-2 text-sm text-slate-500">Your payment was submitted and is taking longer than usual to confirm. Your account will update automatically.</p>
            <Link to="/account" className="mt-6 inline-block"><Button variant="secondary">Go to your account</Button></Link>
          </>
        ) : (
          <>
            <Spinner className="mx-auto h-8 w-8 text-accent" />
            <h1 className="mt-4 text-xl font-semibold">Confirming your payment…</h1>
            <p className="mt-2 text-sm text-slate-500">This usually takes a few seconds.</p>
          </>
        )}
      </Card>
    </div>
  )
}
