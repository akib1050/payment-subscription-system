import { useMutation } from '@tanstack/react-query'
import { useState, type FormEvent } from 'react'
import { Link, useLocation, useNavigate } from 'react-router-dom'
import { Alert, Button, Card, Input } from '../components/ui'
import { api, type AuthResponse } from '../lib/api'
import { useAuth } from '../lib/auth'

export function AuthPage({ mode }: { mode: 'login' | 'register' }) {
  const { signIn } = useAuth()
  const navigate = useNavigate()
  const location = useLocation()
  const [form, setForm] = useState({ fullName: '', email: '', password: '' })
  const isRegister = mode === 'register'

  const submit = useMutation({
    mutationFn: () => api<AuthResponse>(`/auth/${mode}`, {
      method: 'POST',
      body: isRegister ? form : { email: form.email, password: form.password },
    }),
    onSuccess: (response) => {
      signIn(response)
      const from = (location.state as { from?: string } | null)?.from
      navigate(from ?? (response.user.role === 'Admin' ? '/admin' : '/'), { replace: true })
    },
  })

  const onSubmit = (event: FormEvent) => {
    event.preventDefault()
    submit.mutate()
  }
  const field = (name: keyof typeof form) => ({
    value: form[name],
    onChange: (e: React.ChangeEvent<HTMLInputElement>) => setForm({ ...form, [name]: e.target.value }),
  })

  return (
    <div className="mx-auto max-w-sm">
      <h1 className="mb-6 text-center text-2xl font-semibold">{isRegister ? 'Create your account' : 'Sign in'}</h1>
      <Card className="p-6">
        <form onSubmit={onSubmit} className="space-y-4">
          {isRegister && <Input label="Full name" required autoComplete="name" {...field('fullName')} />}
          <Input label="Email" type="email" required autoComplete="email" {...field('email')} />
          <Input
            label="Password" type="password" required minLength={isRegister ? 8 : undefined}
            autoComplete={isRegister ? 'new-password' : 'current-password'} {...field('password')}
          />
          {submit.error && <Alert>{submit.error.message}</Alert>}
          <Button type="submit" busy={submit.isPending} className="w-full">{isRegister ? 'Create account' : 'Sign in'}</Button>
        </form>
      </Card>
      <p className="mt-4 text-center text-sm text-slate-500">
        {isRegister ? 'Already have an account? ' : 'New here? '}
        <Link to={isRegister ? '/login' : '/register'} state={location.state} className="font-medium text-accent">
          {isRegister ? 'Sign in' : 'Create an account'}
        </Link>
      </p>
    </div>
  )
}
