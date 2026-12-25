// @vitest-environment jsdom
// Signing in inside the iPhone app. The app has no company subdomain (its page is capacitor://localhost), so the login
// must go through the cross-company /api/auth/app-login, and an Admin or Manager lands on the employee home (P-071).
// The website keeps its subdomain login and its admin landing. Synthetic token; no request leaves the test.
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const device = vi.hoisted(() => ({ platform: 'web' as 'web' | 'android' | 'ios' }))
const calls = vi.hoisted(() => ({ login: 0, appLogin: 0 }))

vi.mock('@capacitor/core', async (original) => ({
  ...(await original<typeof import('@capacitor/core')>()),
  Capacitor: { isNativePlatform: () => device.platform !== 'web', getPlatform: () => device.platform },
}))

// A synthetic token for an Admin: header.payload.signature, the payload readable as JSON.
const ADMIN_TOKEN = `x.${btoa(JSON.stringify({ sub: 'synthetic-admin', role: 'Admin' }))}.y`

vi.mock('../api/auth', async (original) => ({
  ...(await original<typeof import('../api/auth')>()),
  login: async () => { calls.login++; return { status: 200, data: { token: ADMIN_TOKEN } } },
  appLogin: async () => { calls.appLogin++; return { status: 200, data: { token: ADMIN_TOKEN } } },
  // An older server, which does not know the iPhone app and asks for the photo.
  setInitialPin: async () => ({ status: 200, data: { token: ADMIN_TOKEN, needsReferencePhoto: true } }),
}))
vi.mock('../auth/AuthContext', () => ({
  useAuth: () => ({ saveToken: () => {}, switchProfile: () => {}, mustChangePin: true, role: 'Employee' }),
}))

import { LoginPage } from './LoginPage'
import { SetPinPage } from './SetPinPage'

beforeEach(() => {
  device.platform = 'web'
  calls.login = 0
  calls.appLogin = 0
})
afterEach(() => cleanup())

function signInAsAdmin() {
  render(
    <MemoryRouter initialEntries={[{ pathname: '/login', state: { identifier: '0501111111' } }]}>
      <Routes>
        <Route path="/login" element={<LoginPage />} />
        <Route path="/home" element={<p>employee home</p>} />
        <Route path="/admin" element={<p>admin panel</p>} />
      </Routes>
    </MemoryRouter>,
  )
  ;['5', '2', '7', '3'].forEach((digit, i) =>
    fireEvent.change(screen.getByLabelText(`PIN ${i + 1}`), { target: { value: digit } }))
  fireEvent.click(screen.getByRole('button', { name: 'Daxil ol' }))
}

describe('signing in', () => {
  it('in the iPhone app: through app-login, and an Admin lands on the employee home', async () => {
    device.platform = 'ios'
    signInAsAdmin()
    expect(await screen.findByText('employee home')).toBeTruthy()
    expect(calls).toEqual({ login: 0, appLogin: 1 })
  })

  it('on the website: through the subdomain login, and an Admin lands on the admin panel, as before', async () => {
    signInAsAdmin()
    expect(await screen.findByText('admin panel')).toBeTruthy()
    expect(calls).toEqual({ login: 1, appLogin: 0 })
  })
})

describe('choosing the first PIN', () => {
  function choosePin() {
    const { container } = render(
      <MemoryRouter initialEntries={['/set-pin']}>
        <Routes>
          <Route path="/set-pin" element={<SetPinPage />} />
          <Route path="/home" element={<p>employee home</p>} />
          <Route path="/scan" element={<p>employee home</p>} />
        </Routes>
      </MemoryRouter>,
    )
    container.querySelectorAll('input').forEach((input) => fireEvent.change(input, { target: { value: '8471' } }))
    fireEvent.submit(container.querySelector('form')!)
  }

  it('in the iPhone app: straight home, with no «reference photo» — whether to compare a face is asked later', async () => {
    device.platform = 'ios'
    choosePin()
    expect(await screen.findByText('employee home')).toBeTruthy()
    expect(screen.queryByText('Referans şəkli çəkin')).toBeNull()
  })

  it('on the website the photo step comes, as before', async () => {
    choosePin()
    expect(await screen.findByText('Referans şəkli çəkin')).toBeTruthy()
  })
})
