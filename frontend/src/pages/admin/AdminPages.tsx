import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useMemo, useState } from 'react'
import { Alert, Button, Card, Input, Modal, PageLoader, Pager, Select, StatusPill, Table, Td } from '../../components/ui'
import {
  api, download, newIdempotencyKey,
  type AdminPayment, type Paged, type Plan, type Subscriber, type WebhookEvent, type WebhookEventDetail,
} from '../../lib/api'
import { cardLabel, date, dateTime, intervalLabel, money } from '../../lib/format'

function Customer({ name, email }: { name: string; email: string }) {
  return (
    <div className="flex items-center gap-3">
      <span className="flex h-8 w-8 shrink-0 items-center justify-center rounded-full bg-slate-100 text-xs font-semibold text-slate-600 dark:bg-slate-800 dark:text-slate-300" aria-hidden>
        {name.split(' ').map((part) => part[0]).slice(0, 2).join('').toUpperCase()}
      </span>
      <div>
        <p className="font-medium">{name}</p>
        <p className="text-xs text-slate-500">{email}</p>
      </div>
    </div>
  )
}

// ---- Subscribers ---------------------------------------------------------------------------

export function SubscribersPage() {
  const client = useQueryClient()
  const [search, setSearch] = useState('')
  const [plan, setPlan] = useState('')
  const [status, setStatus] = useState('')
  const [page, setPage] = useState(1)
  const [cancelling, setCancelling] = useState<Subscriber | null>(null)
  const query = { search, plan, status, page }

  const plans = useQuery({ queryKey: ['plans'], queryFn: () => api<Plan[]>('/plans') })
  const subscribers = useQuery({
    queryKey: ['admin', 'subscribers', query],
    queryFn: () => api<Paged<Subscriber>>('/admin/subscribers', { query }),
    placeholderData: (previous) => previous,
  })

  const cancelKey = useMemo(() => newIdempotencyKey(), [cancelling?.subscriptionId])
  const cancel = useMutation({
    mutationFn: (immediately: boolean) =>
      api(`/admin/subscriptions/${cancelling!.subscriptionId}/cancel`, { method: 'POST', body: { immediately }, idempotencyKey: `${cancelKey}-${immediately}` }),
    onSuccess: () => {
      setCancelling(null)
      void client.invalidateQueries({ queryKey: ['admin'] })
    },
  })
  const filter = (set: (value: string) => void) => (e: React.ChangeEvent<HTMLInputElement | HTMLSelectElement>) => { set(e.target.value); setPage(1) }

  return (
    <div className="space-y-6">
      <h1 className="text-2xl font-semibold">Subscribers</h1>
      <Card>
        <div className="flex flex-wrap gap-2 p-4">
          <Input placeholder="Search name or email…" value={search} onChange={filter(setSearch)} className="max-w-xs" aria-label="Search subscribers" />
          <Select value={plan} onChange={filter(setPlan)} aria-label="Filter by plan">
            <option value="">All plans</option>
            {plans.data?.map((p) => <option key={p.key} value={p.key}>{p.name}</option>)}
          </Select>
          <Select value={status} onChange={filter(setStatus)} aria-label="Filter by status">
            <option value="">All statuses</option>
            {['Active', 'Trialing', 'PastDue', 'Canceled', 'Unpaid'].map((s) => <option key={s} value={s}>{s === 'PastDue' ? 'Past due' : s}</option>)}
          </Select>
        </div>
        {subscribers.error && <div className="px-4 pb-4"><Alert>{subscribers.error.message}</Alert></div>}
        {subscribers.isLoading ? <PageLoader /> : (
          <Table head={['Customer', 'Plan', 'Price', 'Payment method', 'Next invoice', 'Started', 'Status', '']} empty={subscribers.data?.items.length === 0}>
            {subscribers.data?.items.map((row) => (
              <tr key={row.subscriptionId}>
                <Td><Customer name={row.customerName} email={row.customerEmail} /></Td>
                <Td>{row.planName}</Td>
                <Td>{money(row.amount, row.currency)} / {intervalLabel(row.interval)}</Td>
                <Td>{cardLabel(row.cardBrand, row.cardLast4)}</Td>
                <Td>{row.cancelAtPeriodEnd ? <span className="text-slate-500">Ends {date(row.currentPeriodEnd)}</span> : date(row.nextInvoiceOn)}</Td>
                <Td>{date(row.startedAt)}</Td>
                <Td><StatusPill status={row.status} /></Td>
                <Td className="text-right">
                  {row.status !== 'Canceled' && <Button variant="ghost" onClick={() => { cancel.reset(); setCancelling(row) }}>Cancel</Button>}
                </Td>
              </tr>
            ))}
          </Table>
        )}
        {subscribers.data && <Pager page={subscribers.data.page} pageSize={subscribers.data.pageSize} total={subscribers.data.total} onPage={setPage} />}
      </Card>

      {cancelling && (
        <Modal title="Cancel subscription" onClose={() => setCancelling(null)}>
          <p className="text-sm text-slate-500">
            {cancelling.customerName} is on the {cancelling.planName} plan, paid through {date(cancelling.currentPeriodEnd)}.
            Cancelling immediately ends access now and does not refund the current period.
          </p>
          {cancel.error && <div className="mt-4"><Alert>{cancel.error.message}</Alert></div>}
          <div className="mt-6 flex flex-wrap justify-end gap-2">
            <Button variant="secondary" onClick={() => setCancelling(null)}>Keep subscription</Button>
            {!cancelling.cancelAtPeriodEnd && (
              <Button variant="secondary" disabled={cancel.isPending} onClick={() => cancel.mutate(false)}>Cancel at period end</Button>
            )}
            <Button variant="danger" disabled={cancel.isPending} onClick={() => cancel.mutate(true)}>Cancel immediately</Button>
          </div>
        </Modal>
      )}
    </div>
  )
}

// ---- Payments ------------------------------------------------------------------------------

function RefundModal({ row, onClose }: { row: AdminPayment; onClose: () => void }) {
  const client = useQueryClient()
  const refundable = row.payment.amount - row.payment.amountRefunded
  const [amount, setAmount] = useState((refundable / 100).toFixed(2))
  const [reason, setReason] = useState('requested_by_customer')
  const cents = Math.round(Number(amount) * 100)
  const valid = Number.isFinite(cents) && cents > 0 && cents <= refundable
  // The key is tied to what is being refunded: a double-click sends the same key and refunds once.
  const idempotencyKey = useMemo(() => newIdempotencyKey(), [cents, reason])

  const refund = useMutation({
    mutationFn: () => api(`/admin/payments/${row.payment.id}/refund`, { method: 'POST', body: { amount: cents, reason }, idempotencyKey }),
    onSuccess: () => {
      void client.invalidateQueries({ queryKey: ['admin'] })
      onClose()
    },
  })

  return (
    <Modal title="Refund payment" onClose={onClose}>
      <div className="space-y-4 text-sm">
        <p className="text-slate-500">
          {row.customerName} paid {money(row.payment.amount, row.payment.currency)} on {date(row.payment.createdAt)}.
          Up to {money(refundable, row.payment.currency)} can be refunded. Refunds cannot be undone.
        </p>
        <Input label={`Amount (${row.payment.currency.toUpperCase()})`} type="number" min="0.01" step="0.01" max={refundable / 100} value={amount} onChange={(e) => setAmount(e.target.value)} />
        <label className="block">
          <span className="mb-1 block font-medium text-slate-700 dark:text-slate-300">Reason</span>
          <Select value={reason} onChange={(e) => setReason(e.target.value)} className="w-full">
            <option value="requested_by_customer">Requested by customer</option>
            <option value="duplicate">Duplicate charge</option>
            <option value="fraudulent">Fraudulent</option>
          </Select>
        </label>
        {refund.error && <Alert>{refund.error.message}</Alert>}
        <div className="flex justify-end gap-2">
          <Button variant="secondary" onClick={onClose}>Keep payment</Button>
          <Button variant="danger" busy={refund.isPending} disabled={!valid} onClick={() => refund.mutate()}>
            Refund {valid ? money(cents, row.payment.currency) : ''}
          </Button>
        </div>
      </div>
    </Modal>
  )
}

const PAYMENT_TABS = [
  { value: '', label: 'All activity' },
  { value: 'subscription', label: 'Subscriptions' },
  { value: 'one-time', label: 'One-time' },
]

export function PaymentsPage() {
  const [search, setSearch] = useState('')
  const [status, setStatus] = useState('')
  const [type, setType] = useState('')
  const [page, setPage] = useState(1)
  const [refunding, setRefunding] = useState<AdminPayment | null>(null)
  const filters = { search, status, type }
  const query = { ...filters, page }
  const payments = useQuery({
    queryKey: ['admin', 'payments', query],
    queryFn: () => api<Paged<AdminPayment>>('/admin/payments', { query }),
    placeholderData: (previous) => previous,
  })

  return (
    <div className="space-y-6">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h1 className="text-2xl font-semibold">Payments</h1>
        <Button variant="secondary" onClick={() => download('/admin/payments/export', filters, 'payments.csv')}>Export CSV</Button>
      </div>
      <Card>
        <div className="flex flex-wrap items-center justify-between gap-2 p-4">
          <div className="flex flex-wrap gap-2">
            <Input placeholder="Search customer or payment ID…" value={search} onChange={(e) => { setSearch(e.target.value); setPage(1) }} className="w-64" aria-label="Search payments" />
            <Select value={status} onChange={(e) => { setStatus(e.target.value); setPage(1) }} aria-label="Filter by status">
              <option value="">All statuses</option>
              <option value="Succeeded">Succeeded</option>
              <option value="Failed">Failed</option>
              <option value="Refunded">Refunded</option>
              <option value="PartiallyRefunded">Partially refunded</option>
              <option value="Processing">Processing</option>
            </Select>
          </div>
          <div className="inline-flex rounded-lg border border-slate-200 p-1 dark:border-slate-800" role="group" aria-label="Payment type">
            {PAYMENT_TABS.map((tab) => (
              <button
                key={tab.value} aria-pressed={type === tab.value} onClick={() => { setType(tab.value); setPage(1) }}
                className={`rounded-md px-3 py-1 text-sm font-medium ${type === tab.value ? 'bg-slate-900 text-white dark:bg-slate-100 dark:text-slate-900' : 'text-slate-600 dark:text-slate-300'}`}
              >
                {tab.label}
              </button>
            ))}
          </div>
        </div>
        {payments.error && <div className="px-4 pb-4"><Alert>{payments.error.message}</Alert></div>}
        {payments.isLoading ? <PageLoader /> : (
          <Table head={['Date', 'Customer', 'Type', 'Method', 'Amount', 'Status', '']} empty={payments.data?.items.length === 0}>
            {payments.data?.items.map((row) => {
              const p = row.payment
              const canRefund = (p.status === 'Succeeded' || p.status === 'PartiallyRefunded') && p.amount > p.amountRefunded
              return (
                <tr key={p.id}>
                  <Td>{dateTime(p.createdAt)}</Td>
                  <Td><Customer name={row.customerName} email={row.customerEmail} /></Td>
                  <Td className="capitalize">{p.type}</Td>
                  <Td>{cardLabel(p.cardBrand, p.cardLast4)}</Td>
                  <Td className="font-medium">
                    {money(p.amount, p.currency)}
                    {p.amountRefunded > 0 && <span className="ml-2 text-xs font-normal text-slate-500">−{money(p.amountRefunded, p.currency)}</span>}
                  </Td>
                  <Td>
                    <span title={p.failureMessage ?? undefined}><StatusPill status={p.status} /></span>
                    {p.failureMessage && <p className="mt-1 max-w-56 truncate text-xs text-slate-500">{p.failureMessage}</p>}
                  </Td>
                  <Td className="text-right">{canRefund && <Button variant="ghost" onClick={() => setRefunding(row)}>Refund</Button>}</Td>
                </tr>
              )
            })}
          </Table>
        )}
        {payments.data && <Pager page={payments.data.page} pageSize={payments.data.pageSize} total={payments.data.total} onPage={setPage} />}
      </Card>
      {refunding && <RefundModal row={refunding} onClose={() => setRefunding(null)} />}
    </div>
  )
}

// ---- Webhooks ------------------------------------------------------------------------------

function WebhookModal({ id, onClose }: { id: string; onClose: () => void }) {
  const client = useQueryClient()
  const detail = useQuery({ queryKey: ['admin', 'webhook', id], queryFn: () => api<WebhookEventDetail>(`/admin/webhooks/${id}`) })
  const replay = useMutation({
    mutationFn: () => api(`/admin/webhooks/${id}/replay`, { method: 'POST' }),
    onSuccess: () => {
      void client.invalidateQueries({ queryKey: ['admin'] })
      onClose()
    },
  })
  const event = detail.data?.event
  const pretty = useMemo(() => {
    try { return JSON.stringify(JSON.parse(detail.data?.payload ?? ''), null, 2) } catch { return detail.data?.payload ?? '' }
  }, [detail.data])

  return (
    <Modal title={event?.type ?? 'Webhook event'} onClose={onClose}>
      {detail.isLoading ? <PageLoader /> : detail.error ? <Alert>{detail.error.message}</Alert> : event && (
        <div className="space-y-4 text-sm">
          <dl className="grid grid-cols-2 gap-x-4 gap-y-2">
            <dt className="text-slate-500">Event ID</dt><dd className="truncate font-mono text-xs">{event.stripeEventId}</dd>
            <dt className="text-slate-500">Status</dt><dd><StatusPill status={event.status} /></dd>
            <dt className="text-slate-500">Attempts</dt><dd>{event.attempts}</dd>
            <dt className="text-slate-500">Received</dt><dd>{dateTime(event.receivedAt)}</dd>
            <dt className="text-slate-500">Processed</dt><dd>{dateTime(event.processedAt)}</dd>
            {event.nextAttemptAt && event.status === 'Failed' && (<><dt className="text-slate-500">Next retry</dt><dd>{dateTime(event.nextAttemptAt)}</dd></>)}
          </dl>
          {event.lastError && <Alert>{event.lastError}</Alert>}
          <pre className="max-h-72 overflow-auto rounded-lg bg-slate-100 p-3 text-xs dark:bg-slate-950">{pretty}</pre>
          {replay.error && <Alert>{replay.error.message}</Alert>}
          <div className="flex items-center justify-between gap-3">
            <p className="text-xs text-slate-500">Handlers are idempotent, so replaying a processed event is safe.</p>
            <Button busy={replay.isPending} disabled={event.status === 'Processing'} onClick={() => replay.mutate()}>Replay event</Button>
          </div>
        </div>
      )}
    </Modal>
  )
}

export function WebhooksPage() {
  const [status, setStatus] = useState('')
  const [type, setType] = useState('')
  const [page, setPage] = useState(1)
  const [open, setOpen] = useState<string | null>(null)
  const query = { status, type, page }
  const events = useQuery({
    queryKey: ['admin', 'webhooks', query],
    queryFn: () => api<Paged<WebhookEvent>>('/admin/webhooks', { query }),
    placeholderData: (previous) => previous,
    refetchInterval: 5000,
  })

  return (
    <div className="space-y-6">
      <div>
        <h1 className="text-2xl font-semibold">Webhooks</h1>
        <p className="mt-1 text-sm text-slate-500">Every Stripe event is stored first, then processed in the background. Failures retry with backoff.</p>
      </div>
      <Card>
        <div className="flex flex-wrap gap-2 p-4">
          <Input placeholder="Filter by type, e.g. invoice." value={type} onChange={(e) => { setType(e.target.value); setPage(1) }} className="max-w-xs" aria-label="Filter by event type" />
          <Select value={status} onChange={(e) => { setStatus(e.target.value); setPage(1) }} aria-label="Filter by status">
            <option value="">All statuses</option>
            {['Pending', 'Processing', 'Processed', 'Ignored', 'Failed', 'DeadLetter'].map((s) => <option key={s} value={s}>{s === 'DeadLetter' ? 'Dead letter' : s}</option>)}
          </Select>
        </div>
        {events.error && <div className="px-4 pb-4"><Alert>{events.error.message}</Alert></div>}
        {events.isLoading ? <PageLoader /> : (
          <Table head={['Received', 'Type', 'Status', 'Attempts', 'Error', '']} empty={events.data?.items.length === 0}>
            {events.data?.items.map((event) => (
              <tr key={event.id}>
                <Td>{dateTime(event.receivedAt)}</Td>
                <Td className="font-mono text-xs">{event.type}</Td>
                <Td><StatusPill status={event.status} /></Td>
                <Td>{event.attempts}</Td>
                <Td className="max-w-64 truncate text-slate-500">{event.lastError ?? ''}</Td>
                <Td className="text-right"><Button variant="ghost" onClick={() => setOpen(event.id)}>View</Button></Td>
              </tr>
            ))}
          </Table>
        )}
        {events.data && <Pager page={events.data.page} pageSize={events.data.pageSize} total={events.data.total} onPage={setPage} />}
      </Card>
      {open && <WebhookModal id={open} onClose={() => setOpen(null)} />}
    </div>
  )
}
