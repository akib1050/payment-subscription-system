import { useQuery } from '@tanstack/react-query'
import { useEffect, useState } from 'react'
import { Area, AreaChart, Bar, BarChart, CartesianGrid, ResponsiveContainer, Tooltip, XAxis, YAxis } from 'recharts'
import { Alert, Card, PageLoader, Select, cx } from '../../components/ui'
import { api, type DashboardMetrics, type Kpi } from '../../lib/api'
import { money } from '../../lib/format'

/** Tracks the theme class so charts can pick the series step chosen for each surface. */
function useIsDark() {
  const [dark, setDark] = useState(() => document.documentElement.classList.contains('dark'))
  useEffect(() => {
    const observer = new MutationObserver(() => setDark(document.documentElement.classList.contains('dark')))
    observer.observe(document.documentElement, { attributes: true, attributeFilter: ['class'] })
    return () => observer.disconnect()
  }, [])
  return dark
}

type TileProps = {
  label: string
  kpi: Kpi
  format: (value: number) => string
  /** For churn and failed payments a rise is bad news, so the tone is inverted. */
  lowerIsBetter?: boolean
}

function KpiTile({ label, kpi, format, lowerIsBetter }: TileProps) {
  const change = kpi.changePercent
  const good = change === null || change === 0 ? null : change > 0 !== !!lowerIsBetter
  return (
    <Card className="p-4">
      <p className="text-sm text-slate-500">{label}</p>
      <p className="mt-1 text-2xl font-semibold tracking-tight">{format(kpi.value)}</p>
      <p className="mt-1 text-xs text-slate-500">
        {change === null ? 'No earlier data' : (
          <>
            {/* Arrow and sign carry the direction; colour only reinforces it. */}
            <span className={cx('font-medium', good === true && 'text-emerald-700 dark:text-emerald-400', good === false && 'text-red-700 dark:text-red-400')}>
              {change > 0 ? '▲ +' : change < 0 ? '▼ ' : ''}{change}%
            </span>{' '}
            vs previous period
          </>
        )}
      </p>
    </Card>
  )
}

function ChartTooltip({ active, payload, label, title }: { active?: boolean; payload?: { value: number }[]; label?: string; title: (label: string) => string }) {
  if (!active || !payload?.length) return null
  return (
    <div className="rounded-lg border border-slate-200 bg-white px-3 py-2 text-xs shadow-md dark:border-slate-700 dark:bg-slate-800">
      <p className="text-slate-500 dark:text-slate-400">{title(label ?? '')}</p>
      <p className="text-sm font-semibold text-slate-900 dark:text-slate-100">{money(payload[0].value)}</p>
    </div>
  )
}

const shortDate = (iso: string) => new Date(`${iso}T00:00:00Z`).toLocaleDateString('en-US', { month: 'short', day: 'numeric', timeZone: 'UTC' })

export function DashboardPage() {
  const [rangeDays, setRangeDays] = useState(30)
  const dark = useIsDark()
  const metrics = useQuery({
    queryKey: ['admin', 'metrics', rangeDays],
    queryFn: () => api<DashboardMetrics>('/admin/metrics', { query: { rangeDays } }),
    placeholderData: (previous) => previous,
  })

  if (metrics.isLoading) return <PageLoader />
  if (metrics.error) return <Alert>{metrics.error.message}</Alert>
  const m = metrics.data!

  // One series per chart, so a single hue; a lighter step is selected for the dark surface.
  const series = dark ? '#818cf8' : '#4f46e5'
  const grid = dark ? '#1e293b' : '#e2e8f0'
  const axis = { fontSize: 12, fill: dark ? '#94a3b8' : '#64748b' }
  const cash = (value: number) => money(value, m.currency)
  const count = (value: number) => value.toLocaleString('en-US')
  const percent = (value: number) => `${value}%`
  const totalRevenue = m.subscriptionRevenue + m.oneTimeRevenue

  return (
    <div className="space-y-6">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h1 className="text-2xl font-semibold">Dashboard</h1>
        <Select value={rangeDays} onChange={(e) => setRangeDays(Number(e.target.value))} aria-label="Date range">
          <option value={7}>Last 7 days</option>
          <option value={30}>Last 30 days</option>
          <option value={90}>Last 90 days</option>
          <option value={365}>Last 12 months</option>
        </Select>
      </div>

      <div className="grid grid-cols-2 gap-4 lg:grid-cols-4">
        <KpiTile label="MRR" kpi={m.mrr} format={cash} />
        <KpiTile label="ARR" kpi={m.arr} format={cash} />
        <KpiTile label="Active subscriptions" kpi={m.activeSubscriptions} format={count} />
        <KpiTile label="Active trials" kpi={m.activeTrials} format={count} />
        <KpiTile label="Net revenue" kpi={m.netRevenue} format={cash} />
        <KpiTile label="New customers" kpi={m.newCustomers} format={count} />
        <KpiTile label="Failed payments" kpi={m.failedPayments} format={count} lowerIsBetter />
        <KpiTile label="Churn rate" kpi={m.churnRate} format={percent} lowerIsBetter />
      </div>

      <Card className="p-6">
        <h2 className="font-semibold">Monthly recurring revenue</h2>
        <p className="text-sm text-slate-500">Daily MRR over the last {m.rangeDays} days</p>
        <div className="mt-4 h-72">
          <ResponsiveContainer width="100%" height="100%">
            <AreaChart data={m.mrrSeries} margin={{ top: 8, right: 8, bottom: 0, left: 0 }}>
              <CartesianGrid stroke={grid} vertical={false} />
              <XAxis dataKey="date" tickFormatter={shortDate} tick={axis} tickLine={false} axisLine={{ stroke: grid }} minTickGap={48} />
              <YAxis tickFormatter={(v: number) => money(v, m.currency, { compact: true })} tick={axis} tickLine={false} axisLine={false} width={56} />
              <Tooltip cursor={{ stroke: axis.fill, strokeWidth: 1 }} content={<ChartTooltip title={shortDate} />} />
              <Area type="monotone" dataKey="mrr" name="MRR" stroke={series} strokeWidth={2} fill={series} fillOpacity={0.1}
                dot={false} activeDot={{ r: 4, stroke: dark ? '#0f172a' : '#ffffff', strokeWidth: 2 }} isAnimationActive={false} />
            </AreaChart>
          </ResponsiveContainer>
        </div>
      </Card>

      <div className="grid gap-6 lg:grid-cols-2">
        <Card className="p-6">
          <h2 className="font-semibold">MRR by plan</h2>
          {m.mrrByPlan.length === 0 ? <p className="py-10 text-center text-sm text-slate-500">No paying subscribers yet.</p> : (
            <>
              <div className="mt-4" style={{ height: m.mrrByPlan.length * 44 + 24 }}>
                <ResponsiveContainer width="100%" height="100%">
                  <BarChart data={m.mrrByPlan} layout="vertical" margin={{ top: 0, right: 8, bottom: 0, left: 0 }} barCategoryGap={12}>
                    <XAxis type="number" tickFormatter={(v: number) => money(v, m.currency, { compact: true })} tick={axis} tickLine={false} axisLine={false} />
                    <YAxis type="category" dataKey="plan" tick={axis} tickLine={false} axisLine={false} width={84} />
                    <Tooltip cursor={{ fill: grid, opacity: 0.5 }} content={<ChartTooltip title={(plan) => `${plan} plan`} />} />
                    <Bar dataKey="mrr" fill={series} radius={[0, 4, 4, 0]} barSize={16} isAnimationActive={false} />
                  </BarChart>
                </ResponsiveContainer>
              </div>
              <table className="mt-4 w-full text-sm">
                <thead className="text-left text-xs uppercase tracking-wide text-slate-500">
                  <tr><th className="py-1 font-medium">Plan</th><th className="py-1 text-right font-medium">Subscribers</th><th className="py-1 text-right font-medium">MRR</th></tr>
                </thead>
                <tbody>
                  {m.mrrByPlan.map((row) => (
                    <tr key={row.plan} className="border-t border-slate-100 dark:border-slate-800">
                      <td className="py-1.5">{row.plan}</td><td className="py-1.5 text-right">{row.subscribers}</td><td className="py-1.5 text-right font-medium">{cash(row.mrr)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </>
          )}
        </Card>

        <Card className="p-6">
          <h2 className="font-semibold">Revenue in this period</h2>
          <p className="mt-3 text-3xl font-semibold tracking-tight">{cash(totalRevenue)}</p>
          <p className="text-sm text-slate-500">Collected, net of refunds</p>
          <dl className="mt-5 space-y-3 text-sm">
            {[
              { label: 'Subscriptions', value: m.subscriptionRevenue },
              { label: 'One-time payments', value: m.oneTimeRevenue },
            ].map((row) => (
              <div key={row.label} className="flex items-baseline justify-between border-t border-slate-100 pt-3 dark:border-slate-800">
                <dt className="text-slate-500">{row.label}</dt>
                <dd className="font-medium">
                  {cash(row.value)}
                  <span className="ml-2 font-normal text-slate-500">{totalRevenue ? Math.round((row.value / totalRevenue) * 100) : 0}%</span>
                </dd>
              </div>
            ))}
            <div className="flex items-baseline justify-between border-t border-slate-100 pt-3 dark:border-slate-800">
              <dt className="text-slate-500">Renewal rate</dt><dd className="font-medium">{m.renewalRate.value}%</dd>
            </div>
          </dl>
        </Card>
      </div>
    </div>
  )
}
