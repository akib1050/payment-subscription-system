import { useEffect, useState } from 'react'
import { Link, NavLink, Navigate, Outlet, useLocation } from 'react-router-dom'
import { useAuth } from '../lib/auth'
import type { Role } from '../lib/api'
import { Button, PageLoader, cx } from './ui'

function useTheme() {
  const [dark, setDark] = useState(() => {
    const stored = localStorage.getItem('paymenthub.theme')
    return stored ? stored === 'dark' : window.matchMedia('(prefers-color-scheme: dark)').matches
  })
  useEffect(() => {
    document.documentElement.classList.toggle('dark', dark)
  }, [dark])
  const toggle = () => setDark((current) => {
    localStorage.setItem('paymenthub.theme', current ? 'light' : 'dark')
    return !current
  })
  return { dark, toggle }
}

function ThemeToggle() {
  const { dark, toggle } = useTheme()
  return (
    <Button variant="ghost" onClick={toggle} aria-label={dark ? 'Switch to light theme' : 'Switch to dark theme'} className="px-2">
      {dark ? '☀' : '☾'}
    </Button>
  )
}

export function Logo() {
  return (
    <Link to="/" className="flex items-center gap-2 text-lg font-semibold tracking-tight">
      <span className="flex h-7 w-7 items-center justify-center rounded-lg bg-accent text-sm font-bold text-white">P</span>
      PaymentHub
    </Link>
  )
}

/** Redirects to sign-in when signed out, and away when the role does not match. */
export function RequireAuth({ role }: { role?: Role }) {
  const { user, loading } = useAuth()
  const location = useLocation()
  if (loading) return <PageLoader />
  if (!user) return <Navigate to="/login" state={{ from: location.pathname + location.search }} replace />
  if (role && user.role !== role) return <Navigate to="/" replace />
  return <Outlet />
}

export function CustomerLayout() {
  const { user, signOut } = useAuth()
  const link = ({ isActive }: { isActive: boolean }) =>
    cx('rounded-md px-3 py-1.5 text-sm font-medium', isActive ? 'text-accent' : 'text-slate-600 hover:text-slate-900 dark:text-slate-300 dark:hover:text-white')
  return (
    <div className="min-h-screen">
      <header className="border-b border-slate-200 bg-white dark:border-slate-800 dark:bg-slate-900">
        <div className="mx-auto flex h-14 max-w-6xl items-center justify-between px-4">
          <div className="flex items-center gap-6">
            <Logo />
            <nav className="hidden items-center gap-1 sm:flex">
              <NavLink to="/" end className={link}>Pricing</NavLink>
              {user && <NavLink to="/account" className={link}>Account</NavLink>}
              {user?.role === 'Admin' && <NavLink to="/admin" className={link}>Admin</NavLink>}
            </nav>
          </div>
          <div className="flex items-center gap-2">
            <ThemeToggle />
            {user ? (
              <>
                <span className="hidden text-sm text-slate-500 sm:inline">{user.email}</span>
                <Button variant="secondary" onClick={signOut}>Sign out</Button>
              </>
            ) : (
              <>
                <Link to="/login" className="px-3 text-sm font-medium text-slate-600 hover:text-slate-900 dark:text-slate-300">Sign in</Link>
                <Link to="/register"><Button>Get started</Button></Link>
              </>
            )}
          </div>
        </div>
      </header>
      <main className="mx-auto max-w-6xl px-4 py-10">
        <Outlet />
      </main>
    </div>
  )
}

const ADMIN_NAV = [
  { to: '/admin', label: 'Dashboard', end: true },
  { to: '/admin/subscribers', label: 'Subscribers' },
  { to: '/admin/payments', label: 'Payments' },
  { to: '/admin/webhooks', label: 'Webhooks' },
]

export function AdminLayout() {
  const { user, signOut } = useAuth()
  return (
    <div className="min-h-screen md:flex">
      <aside className="flex shrink-0 flex-col bg-slate-900 text-slate-300 md:sticky md:top-0 md:h-screen md:w-56 md:self-start md:overflow-y-auto">
        <div className="px-5 py-5 text-white"><Logo /></div>
        <nav className="flex gap-1 overflow-x-auto px-3 pb-3 md:flex-1 md:flex-col md:overflow-visible">
          {ADMIN_NAV.map((item) => (
            <NavLink
              key={item.to} to={item.to} end={item.end}
              className={({ isActive }) => cx(
                'rounded-lg px-3 py-2 text-sm font-medium whitespace-nowrap',
                isActive ? 'bg-slate-800 text-white' : 'hover:bg-slate-800/60 hover:text-white',
              )}
            >
              {item.label}
            </NavLink>
          ))}
        </nav>
        <div className="hidden border-t border-slate-800 p-4 text-sm md:block">
          <p className="truncate text-slate-400">{user?.email}</p>
          <div className="mt-2 flex items-center gap-3">
            <Link to="/" className="hover:text-white">Storefront</Link>
            <button onClick={signOut} className="hover:text-white">Sign out</button>
          </div>
        </div>
      </aside>
      <div className="min-w-0 flex-1">
        <div className="flex justify-end px-6 pt-4"><ThemeToggle /></div>
        <main className="px-6 pb-12">
          <Outlet />
        </main>
      </div>
    </div>
  )
}
