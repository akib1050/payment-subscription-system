import { useQuery, useQueryClient } from '@tanstack/react-query'
import { createContext, useCallback, useContext, useMemo, type ReactNode } from 'react'
import { api, tokenStore, type AuthResponse, type User } from './api'

type AuthContextValue = {
  user: User | null
  loading: boolean
  signIn: (response: AuthResponse) => void
  signOut: () => void
}

const AuthContext = createContext<AuthContextValue | null>(null)

export function AuthProvider({ children }: { children: ReactNode }) {
  const client = useQueryClient()
  const { data, isLoading } = useQuery({
    queryKey: ['me'],
    queryFn: () => (tokenStore.get() ? api<User>('/auth/me') : Promise.resolve(null)),
    retry: false,
    staleTime: Infinity,
  })

  const signIn = useCallback((response: AuthResponse) => {
    tokenStore.set(response.token)
    client.clear()
    client.setQueryData(['me'], response.user)
  }, [client])

  const signOut = useCallback(() => {
    tokenStore.clear()
    client.clear()
    client.setQueryData(['me'], null)
  }, [client])

  const value = useMemo(() => ({ user: data ?? null, loading: isLoading, signIn, signOut }), [data, isLoading, signIn, signOut])
  return <AuthContext.Provider value={value}>{children}</AuthContext.Provider>
}

export function useAuth() {
  const context = useContext(AuthContext)
  if (!context) throw new Error('useAuth must be used inside AuthProvider')
  return context
}
