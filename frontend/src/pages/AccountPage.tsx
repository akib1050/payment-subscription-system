import { Elements, PaymentElement, useElements, useStripe } from '@stripe/react-stripe-js'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useMemo, useState, type FormEvent } from 'react'
import { Link, useSearchParams } from 'react-router-dom'
import { Alert, Button, Card, Modal, PageLoader, Pager, Select, StatusPill, Table, Td } from '../components/ui'
import {
  api, download, newIdempotencyKey,
  type Invoice, type Paged, type Payment, type PaymentMethod, type ProrationPreview, type Subscription,
} from '../lib/api'
import { cardLabel, date, intervalLabel, money } from '../lib/format'
import { getStripe, stripeAppearance } from './CheckoutPage'
import { useConfig, usePlans, useSubscription } from './PricingPage'

function SubscriptionCard({ subscription }: { subscription: Subscription }) {
  const client = useQueryClient()
  // A fresh key per click target: the same click retried reuses it, the next action gets a new one.
  const [key, setKey] = useState(newIdempotencyKey)
  const toggle = useMutation({
    mutationFn: () => api<Subscription>(`/subscriptions/me/${subscription.cancelAtPeriodEnd ? 'resume' : 'cancel'}`, { method: 'POST', idempotencyKey: key }),
    onSuccess: (updated) => {
      client.setQueryData(['subscription'], updated)
      setKey(newIdempotencyKey())
    },
  })

  return (
    <Card className="p-6">
      <div className="flex flex-wrap items-start justify-between gap-4">
        <div>
          <div className="flex items-center gap-3">
            <h2 className="text-xl font-semibold">{subscription.planName}</h2>
            <StatusPill status={subscription.status} />
          </div>
          <p className="mt-1 text-slate-500">
            {money(subscription.amount, subscription.currency)} / {intervalLabel(subscription.interval)}
          </p>
        </div>
        <div className="flex gap-2">
          <Link to="/"><Button variant="secondary">Change plan</Button></Link>
          <Button variant={subscription.cancelAtPeriodEnd ? 'primary' : 'ghost'} busy={toggle.isPending} onClick={() => toggle.mutate()}>
            {subscription.cancelAtPeriodEnd ? 'Resume subscription' : 'Cancel subscription'}
          </Button>
        </div>
      </div>
      <div className="mt-5 space-y-3">
        {subscription.cancelAtPeriodEnd ? (
          <Alert tone="info">Your subscription is cancelled and will end on {date(subscription.currentPeriodEnd)}. You keep access until then.</Alert>
        ) : subscription.status === 'Trialing' ? (
          <p className="text-sm text-slate-500">Free trial ends on {date(subscription.trialEnd)}. Your first charge happens then.</p>
        ) : (
          <p className="text-sm text-slate-500">Next invoice of {money(subscription.amount, subscription.currency)} on {date(subscription.currentPeriodEnd)}.</p>
        )}
        {subscription.status === 'PastDue' && <Alert>Your last payment failed. Update your payment method to keep your subscription.</Alert>}
        {toggle.error && <Alert>{toggle.error.message}</Alert>}
      </div>
    </Card>
  )
}

function ChangePlanModal({ priceId, onClose }: { priceId: string; onClose: () => void }) {
  const client = useQueryClient()
  const plans = usePlans()
  const idempotencyKey = useMemo(() => newIdempotencyKey(), [priceId])
  const preview = useQuery({
    queryKey: ['proration', priceId],
    queryFn: () => api<ProrationPreview>('/subscriptions/me/proration-preview', { query: { priceId } }),
    retry: false,
  })
  const change = useMutation({
    mutationFn: () => api<Subscription>('/subscriptions/me/change-plan', { method: 'POST', body: { priceId }, idempotencyKey }),
    onSuccess: (updated) => {
      client.setQueryData(['subscription'], updated)
      void client.invalidateQueries({ queryKey: ['payments'] })
      onClose()
    },
  })

  const plan = plans.data?.find((p) => p.prices.some((x) => x.id === priceId))
  const price = plan?.prices.find((x) => x.id === priceId)

  return (
    <Modal title={`Switch to ${plan?.name ?? 'new plan'}`} onClose={onClose}>
      {preview.isLoading ? <PageLoader /> : preview.error ? <Alert>{preview.error.message}</Alert> : preview.data && (
        <div className="space-y-4 text-sm">
          <ul className="space-y-1.5">
            {preview.data.lines.map((line, index) => (
              <li key={index} className="flex justify-between gap-4">
                <span className="text-slate-500">{line.description}</span>
                <span className="shrink-0">{money(line.amount, preview.data.currency)}</span>
              </li>
            ))}
          </ul>
          <dl className="space-y-1.5 border-t border-slate-200 pt-4 dark:border-slate-800">
            <div className="flex justify-between text-base font-semibold">
              <dt>Due today</dt><dd>{money(Math.max(0, preview.data.amountDueNow), preview.data.currency)}</dd>
            </div>
            <div className="flex justify-between text-slate-500">
              <dt>Then</dt>
              <dd>{money(preview.data.newRecurringAmount, preview.data.currency)}{price ? ` / ${intervalLabel(price.interval)}` : ''} from {date(preview.data.nextChargeAt)}</dd>
            </div>
          </dl>
          <p className="text-slate-500">The prorated difference is charged to your default payment method now. If that charge fails, your plan stays as it is.</p>
          {change.error && <Alert>{change.error.message}</Alert>}
          <div className="flex justify-end gap-2">
            <Button variant="secondary" onClick={onClose}>Keep current plan</Button>
            <Button busy={change.isPending} onClick={() => change.mutate()}>Confirm change</Button>
          </div>
        </div>
      )}
    </Modal>
  )
}

function AddCardForm({ onDone }: { onDone: () => void }) {
  const stripe = useStripe()
  const elements = useElements()
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)

  const onSubmit = async (event: FormEvent) => {
    event.preventDefault()
    if (!stripe || !elements) return
    setBusy(true)
    const result = await stripe.confirmSetup({ elements, confirmParams: { return_url: `${window.location.origin}/account` }, redirect: 'if_required' })
    setBusy(false)
    if (result.error) setError(result.error.message ?? 'Could not save this card.')
    else onDone()
  }

  return (
    <form onSubmit={onSubmit} className="space-y-4">
      <PaymentElement />
      {error && <Alert>{error}</Alert>}
      <Button type="submit" busy={busy} disabled={!stripe} className="w-full">Save card</Button>
    </form>
  )
}

function PaymentMethods() {
  const client = useQueryClient()
  const config = useConfig()
  const methods = useQuery({ queryKey: ['payment-methods'], queryFn: () => api<PaymentMethod[]>('/payment-methods') })
  const refresh = () => client.invalidateQueries({ queryKey: ['payment-methods'] })

  const setup = useMutation({
    mutationFn: () => api<{ clientSecret: string }>('/payment-methods/setup-intent', { method: 'POST', idempotencyKey: newIdempotencyKey() }),
  })
  const makeDefault = useMutation({ mutationFn: (id: string) => api(`/payment-methods/${id}/default`, { method: 'POST' }), onSuccess: refresh })
  const remove = useMutation({ mutationFn: (id: string) => api(`/payment-methods/${id}`, { method: 'DELETE' }), onSuccess: refresh })
  const error = methods.error ?? setup.error ?? makeDefault.error ?? remove.error

  return (
    <Card className="p-6">
      <div className="flex items-center justify-between">
        <h2 className="font-semibold">Payment methods</h2>
        <Button variant="secondary" busy={setup.isPending} onClick={() => setup.mutate()}>Add a card</Button>
      </div>
      {error && <div className="mt-4"><Alert>{error.message}</Alert></div>}
      <ul className="mt-4 divide-y divide-slate-100 dark:divide-slate-800">
        {methods.data?.map((method) => (
          <li key={method.id} className="flex flex-wrap items-center justify-between gap-3 py-3 text-sm">
            <div>
              <span className="font-medium">{cardLabel(method.brand, method.last4)}</span>
              <span className="ml-3 text-slate-500">Expires {String(method.expMonth).padStart(2, '0')}/{String(method.expYear).slice(-2)}</span>
              {method.isDefault && <span className="ml-3 rounded-md bg-slate-100 px-2 py-0.5 text-xs font-medium dark:bg-slate-800">Default</span>}
            </div>
            {!method.isDefault && (
              <div className="flex gap-1">
                <Button variant="ghost" onClick={() => makeDefault.mutate(method.id)} disabled={makeDefault.isPending}>Make default</Button>
                <Button variant="ghost" onClick={() => remove.mutate(method.id)} disabled={remove.isPending}>Remove</Button>
              </div>
            )}
          </li>
        ))}
        {methods.data?.length === 0 && <li className="py-6 text-center text-sm text-slate-500">No saved cards.</li>}
      </ul>
      {setup.data && config.data && (
        <Modal title="Add a card" onClose={setup.reset}>
          <Elements stripe={getStripe(config.data.stripePublishableKey)} options={{ clientSecret: setup.data.clientSecret, appearance: stripeAppearance() }}>
            <AddCardForm onDone={() => { setup.reset(); void refresh() }} />
          </Elements>
        </Modal>
      )}
    </Card>
  )
}

function InvoiceModal({ id, onClose }: { id: string; onClose: () => void }) {
  const invoice = useQuery({ queryKey: ['invoice', id], queryFn: () => api<Invoice>(`/invoices/${id}`) })
  const data = invoice.data
  return (
    <Modal title={data?.number ? `Invoice ${data.number}` : 'Invoice'} onClose={onClose}>
      {invoice.isLoading ? <PageLoader /> : invoice.error ? <Alert>{invoice.error.message}</Alert> : data && (
        <div className="space-y-4 text-sm">
          <div className="flex items-center justify-between">
            <span className="text-slate-500">{date(data.periodStart)} – {date(data.periodEnd)}</span>
            <StatusPill status={data.status} />
          </div>
          <ul className="space-y-1.5 border-t border-slate-200 pt-4 dark:border-slate-800">
            {data.lines.map((line, index) => (
              <li key={index} className="flex justify-between gap-4"><span>{line.description}</span><span className="shrink-0">{money(line.amount, data.currency)}</span></li>
            ))}
          </ul>
          <dl className="space-y-1.5 border-t border-slate-200 pt-4 dark:border-slate-800">
            <div className="flex justify-between"><dt className="text-slate-500">Subtotal</dt><dd>{money(data.subtotal, data.currency)}</dd></div>
            <div className="flex justify-between font-semibold"><dt>Total</dt><dd>{money(data.total, data.currency)}</dd></div>
            <div className="flex justify-between"><dt className="text-slate-500">Paid</dt><dd>{money(data.amountPaid, data.currency)}</dd></div>
          </dl>
          {data.invoicePdfUrl && <a href={data.invoicePdfUrl} target="_blank" rel="noreferrer" className="font-medium text-accent">Download PDF ↗</a>}
        </div>
      )}
    </Modal>
  )
}

function PaymentHistory() {
  const [status, setStatus] = useState('')
  const [page, setPage] = useState(1)
  const [invoiceId, setInvoiceId] = useState<string | null>(null)
  const query = { status, page, pageSize: 10 }
  const payments = useQuery({ queryKey: ['payments', query], queryFn: () => api<Paged<Payment>>('/payments', { query }), placeholderData: (previous) => previous })

  return (
    <Card>
      <div className="flex flex-wrap items-center justify-between gap-3 p-6 pb-3">
        <h2 className="font-semibold">Payment history</h2>
        <div className="flex gap-2">
          <Select value={status} onChange={(e) => { setStatus(e.target.value); setPage(1) }} aria-label="Filter by status">
            <option value="">All statuses</option>
            <option value="Succeeded">Succeeded</option>
            <option value="Failed">Failed</option>
            <option value="Refunded">Refunded</option>
            <option value="PartiallyRefunded">Partially refunded</option>
          </Select>
          <Button variant="secondary" onClick={() => download('/payments/export', { status }, 'payments.csv')}>Export CSV</Button>
        </div>
      </div>
      {payments.error && <div className="px-6 pb-3"><Alert>{payments.error.message}</Alert></div>}
      <Table head={['Date', 'Description', 'Method', 'Amount', 'Status', '']} empty={payments.data?.items.length === 0}>
        {payments.data?.items.map((payment) => (
          <tr key={payment.id}>
            <Td>{date(payment.createdAt)}</Td>
            <Td>{payment.invoiceNumber ? `Invoice ${payment.invoiceNumber}` : payment.description ?? 'Payment'}</Td>
            <Td>{cardLabel(payment.cardBrand, payment.cardLast4)}</Td>
            <Td className="font-medium">
              {money(payment.amount, payment.currency)}
              {payment.amountRefunded > 0 && <span className="ml-2 text-xs font-normal text-slate-500">({money(payment.amountRefunded, payment.currency)} refunded)</span>}
            </Td>
            <Td><StatusPill status={payment.status} /></Td>
            <Td className="text-right">
              {payment.invoiceId && <button className="font-medium text-accent" onClick={() => setInvoiceId(payment.invoiceId)}>View invoice</button>}
            </Td>
          </tr>
        ))}
      </Table>
      {payments.data && <Pager page={payments.data.page} pageSize={payments.data.pageSize} total={payments.data.total} onPage={setPage} />}
      {invoiceId && <InvoiceModal id={invoiceId} onClose={() => setInvoiceId(null)} />}
    </Card>
  )
}

export function AccountPage() {
  const subscription = useSubscription()
  const [params, setParams] = useSearchParams()
  const changeTo = params.get('change')

  if (subscription.isLoading) return <PageLoader />

  return (
    <div className="space-y-6">
      <h1 className="text-2xl font-semibold">Account &amp; billing</h1>
      {subscription.error && <Alert>{subscription.error.message}</Alert>}
      {subscription.data ? (
        <SubscriptionCard subscription={subscription.data} />
      ) : (
        <Card className="p-8 text-center">
          <p className="text-slate-500">You do not have an active subscription.</p>
          <Link to="/" className="mt-4 inline-block"><Button>View plans</Button></Link>
        </Card>
      )}
      {subscription.data && <PaymentMethods />}
      <PaymentHistory />
      {changeTo && subscription.data && changeTo !== subscription.data.priceId && (
        <ChangePlanModal priceId={changeTo} onClose={() => setParams({}, { replace: true })} />
      )}
    </div>
  )
}
