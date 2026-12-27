import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { BrowserRouter, Navigate, Route, Routes } from 'react-router-dom'
import { AdminLayout, CustomerLayout, RequireAuth } from './components/Layout'
import { ApiError } from './lib/api'
import { AuthProvider } from './lib/auth'
import { AccountPage } from './pages/AccountPage'
import { AuthPage } from './pages/AuthPage'
import { CheckoutCompletePage, CheckoutPage } from './pages/CheckoutPage'
import { PricingPage } from './pages/PricingPage'
import { PaymentsPage, SubscribersPage, WebhooksPage } from './pages/admin/AdminPages'
import { DashboardPage } from './pages/admin/DashboardPage'

const queryClient = new QueryClient({
  defaultOptions: {
    queries: {
      refetchOnWindowFocus: false,
      // Client errors will not fix themselves; only retry network and server failures.
      retry: (failures, error) => !(error instanceof ApiError && error.status < 500) && failures < 2,
    },
  },
})

export default function App() {
  return (
    <QueryClientProvider client={queryClient}>
      <AuthProvider>
        <BrowserRouter>
          <Routes>
            <Route element={<CustomerLayout />}>
              <Route index element={<PricingPage />} />
              <Route path="login" element={<AuthPage mode="login" />} />
              <Route path="register" element={<AuthPage mode="register" />} />
              <Route element={<RequireAuth />}>
                <Route path="checkout/complete" element={<CheckoutCompletePage />} />
                <Route path="checkout/:priceId" element={<CheckoutPage />} />
                <Route path="account" element={<AccountPage />} />
              </Route>
            </Route>
            <Route element={<RequireAuth role="Admin" />}>
              <Route path="admin" element={<AdminLayout />}>
                <Route index element={<DashboardPage />} />
                <Route path="subscribers" element={<SubscribersPage />} />
                <Route path="payments" element={<PaymentsPage />} />
                <Route path="webhooks" element={<WebhooksPage />} />
              </Route>
            </Route>
            <Route path="*" element={<Navigate to="/" replace />} />
          </Routes>
        </BrowserRouter>
      </AuthProvider>
    </QueryClientProvider>
  )
}
