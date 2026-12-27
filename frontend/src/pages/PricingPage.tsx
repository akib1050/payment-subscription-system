import { useQuery } from '@tanstack/react-query'
import { useState } from 'react'
import { Link } from 'react-router-dom'
import { Alert, Card, PageLoader, cx } from '../components/ui'
import { api, type AppConfig, type Interval, type Plan, type Subscription } from '../lib/api'
import { useAuth } from '../lib/auth'
import { money } from '../lib/format'

export const usePlans = () => useQuery({ queryKey: ['plans'], queryFn: () => api<Plan[]>('/plans'), staleTime: 60_000 })
export const useConfig = () => useQuery({ queryKey: ['config'], queryFn: () => api<AppConfig>('/config'), staleTime: Infinity })
export const useSubscription = (enabled = true) =>
  useQuery({ queryKey: ['subscription'], queryFn: () => api<Subscription | undefined>('/subscriptions/me').then((s) => s ?? null), enabled })

export function IntervalToggle({ value, onChange, saving }: { value: Interval; onChange: (v: Interval) => void; saving?: number }) {
  return (
    <div className="inline-flex rounded-lg border border-slate-200 bg-white p-1 dark:border-slate-800 dark:bg-slate-900" role="group" aria-label="Billing interval">
      {(['Month', 'Year'] as const).map((interval) => (
        <button
          key={interval} onClick={() => onChange(interval)} aria-pressed={value === interval}
          className={cx('rounded-md px-4 py-1.5 text-sm font-medium', value === interval ? 'bg-accent text-white' : 'text-slate-600 dark:text-slate-300')}
        >
          {interval === 'Month' ? 'Monthly' : 'Yearly'}
          {interval === 'Year' && !!saving && (
            <span className={cx('ml-2 rounded px-1.5 py-0.5 text-xs', value === 'Year' ? 'bg-white/20' : 'bg-emerald-100 text-emerald-800 dark:bg-emerald-950 dark:text-emerald-300')}>
              Save {saving}%
            </span>
          )}
        </button>
      ))}
    </div>
  )
}

/** Largest yearly discount across plans, for the toggle badge. */
export function yearlySaving(plans: Plan[]) {
  const savings = plans.map((plan) => {
    const month = plan.prices.find((p) => p.interval === 'Month')
    const year = plan.prices.find((p) => p.interval === 'Year')
    return month && year ? Math.round((1 - year.amount / (month.amount * 12)) * 100) : 0
  })
  return Math.max(0, ...savings)
}

export function PricingPage() {
  const { user } = useAuth()
  const plans = usePlans()
  const config = useConfig()
  const subscription = useSubscription(!!user)
  const [interval, setInterval] = useState<Interval>('Month')

  if (plans.isLoading) return <PageLoader />
  if (plans.error) return <Alert>{plans.error.message}</Alert>
  const list = plans.data ?? []
  const current = subscription.data

  return (
    <div>
      <div className="mx-auto max-w-2xl text-center">
        <h1 className="text-4xl font-semibold tracking-tight">Simple pricing for every team</h1>
        <p className="mt-3 text-slate-500">
          {config.data?.trialDays ? `Start with a ${config.data.trialDays}-day free trial. ` : ''}Change or cancel any time.
        </p>
        <div className="mt-6"><IntervalToggle value={interval} onChange={setInterval} saving={yearlySaving(list)} /></div>
      </div>

      {config.data && !config.data.paymentsEnabled && (
        <div className="mx-auto mt-6 max-w-2xl">
          <Alert tone="info">Stripe is not configured on the server yet, so checkout is disabled. Add test keys to enable it.</Alert>
        </div>
      )}

      <div className="mt-10 grid gap-6 md:grid-cols-3">
        {list.map((plan, index) => {
          const price = plan.prices.find((p) => p.interval === interval)
          if (!price) return null
          const isCurrent = current?.priceId === price.id
          const featured = index === 1
          return (
            <Card key={plan.id} className={cx('flex flex-col p-6', featured && 'border-accent ring-1 ring-accent')}>
              <div className="flex items-center justify-between">
                <h2 className="text-lg font-semibold">{plan.name}</h2>
                {featured && <span className="rounded-md bg-accent/10 px-2 py-0.5 text-xs font-medium text-accent">Most popular</span>}
              </div>
              <p className="mt-1 text-sm text-slate-500">{plan.description}</p>
              <p className="mt-5">
                <span className="text-4xl font-semibold tracking-tight">{money(price.amount, price.currency)}</span>
                <span className="text-sm text-slate-500"> / {interval === 'Year' ? 'year' : 'month'}</span>
              </p>
              <ul className="mt-6 flex-1 space-y-2 text-sm">
                {plan.features.map((feature) => (
                  <li key={feature} className="flex gap-2"><span className="text-emerald-600" aria-hidden>✓</span>{feature}</li>
                ))}
              </ul>
              {isCurrent ? (
                <span className="mt-6 rounded-lg border border-slate-200 py-2 text-center text-sm font-medium text-slate-500 dark:border-slate-700">Current plan</span>
              ) : (
                <Link
                  to={current ? `/account?change=${price.id}` : `/checkout/${price.id}`}
                  aria-disabled={!price.purchasable}
                  className={cx(
                    'mt-6 rounded-lg py-2 text-center text-sm font-medium',
                    featured ? 'bg-accent text-white hover:bg-accent-hover' : 'border border-slate-300 hover:bg-slate-50 dark:border-slate-700 dark:hover:bg-slate-800',
                    !price.purchasable && 'pointer-events-none opacity-50',
                  )}
                >
                  {current ? 'Switch to this plan' : config.data?.trialDays ? 'Start free trial' : 'Subscribe'}
                </Link>
              )}
            </Card>
          )
        })}
      </div>
    </div>
  )
}
