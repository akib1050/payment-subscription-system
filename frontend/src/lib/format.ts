/** Formats integer minor units (cents) as currency. */
export function money(minorUnits: number, currency = 'usd', options: { compact?: boolean } = {}) {
  const value = minorUnits / 100
  return new Intl.NumberFormat('en-US', {
    style: 'currency',
    currency: currency.toUpperCase(),
    notation: options.compact ? 'compact' : 'standard',
    minimumFractionDigits: options.compact || Number.isInteger(value) ? 0 : 2,
    maximumFractionDigits: options.compact ? 1 : 2,
  }).format(value)
}

export const date = (iso: string | null | undefined) =>
  iso ? new Date(iso).toLocaleDateString('en-US', { month: 'short', day: 'numeric', year: 'numeric' }) : '—'

export const dateTime = (iso: string | null | undefined) =>
  iso ? new Date(iso).toLocaleString('en-US', { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit', second: '2-digit' }) : '—'

export const intervalLabel = (interval: 'Month' | 'Year') => (interval === 'Year' ? 'year' : 'month')

export const cardLabel = (brand: string | null, last4: string | null) =>
  last4 ? `${brand ? brand[0].toUpperCase() + brand.slice(1) : 'Card'} •••• ${last4}` : '—'

/** Splits "PastDue" into "Past due". */
export const humanize = (value: string) => {
  const spaced = value.replace(/([a-z])([A-Z])/g, '$1 $2').toLowerCase()
  return spaced[0].toUpperCase() + spaced.slice(1)
}
