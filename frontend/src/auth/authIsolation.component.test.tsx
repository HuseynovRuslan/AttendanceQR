// @vitest-environment jsdom
// A 401 on a crew phone: the session of the person holding the phone ends only for a refusal of THEIR token, still
// active. A refusal of another account's token — a saved profile's request, or a late answer to a request made before
// a switch — changes nothing: whoever is signed in stays, and the saved list stays as it is. And a switch made while a
// scan of the person leaving is still on its way. Real api/client on the wire; synthetic people.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { act, cleanup, render } from '@testing-library/react'
import { MemoryRouter, Route, Routes } from 'react-router-dom'

vi.mock('../lib/push', () => ({ resyncPushForToken: vi.fn(async () => {}) }))
vi.mock('../api/attendance', () => ({ getMyProfile: vi.fn(async () => ({ status: 403, data: null })) }))

import { apiRequest, getToken, setToken } from '../api/client'
import { holdReloads } from '../lib/chunkLoad'
import { AuthProvider, useAuth } from './AuthContext'

function jwt(sub: string): string {
  const b64 = (o: object) => btoa(JSON.stringify(o)).replace(/=+$/, '').replace(/\+/g, '-').replace(/\//g, '_')
  return `${b64({ alg: 'HS256' })}.${b64({ sub, role: 'Employee' })}.sig`
}

const A = 'emp-a'
const B = 'emp-b'

function saveProfiles(...owners: string[]) {
  localStorage.setItem('attendanceqr.profiles', JSON.stringify(owners.map((o, i) => ({ employeeId: o, name: o, token: jwt(o), addedAtMs: i }))))
}

let auth: ReturnType<typeof useAuth> | null = null
function Probe() {
  auth = useAuth()
  return <span>{auth.isAuthenticated ? 'in' : 'out'}</span>
}

function mount() {
  return render(
    <MemoryRouter initialEntries={['/home']}>
      <AuthProvider>
        <Routes>
          <Route path="/home" element={<Probe />} />
          <Route path="/login" element={<span>login</span>} />
        </Routes>
      </AuthProvider>
    </MemoryRouter>,
  )
}

/** The server refuses every token in `dead`; `during` runs while a request is on the wire. */
let dead = new Set<string>()
let during: (() => void) | null = null

beforeEach(() => {
  dead = new Set()
  during = null
  vi.stubGlobal('fetch', vi.fn(async (_url: string, init: { headers: Record<string, string> }) => {
    const token = init.headers.Authorization?.replace('Bearer ', '') ?? ''
    during?.()
    return { status: dead.has(token) ? 401 : 200, text: async () => '{}' }
  }))
})
afterEach(() => {
  cleanup()
  localStorage.clear()
  vi.unstubAllGlobals()
  auth = null
})

describe('a 401 for one account on a phone that holds two', () => {
  it('A’s saved token refused while B is signed in: B stays, on the same screen; the saved list is left as it is', async () => {
    saveProfiles(A, B)
    setToken(jwt(B))
    const view = mount()
    expect(auth!.profiles.map((p) => p.employeeId)).toEqual([A, B])
    dead.add(jwt(A))

    await act(async () => { await apiRequest('/api/attendance/scan', { method: 'POST', asOwner: A }) })

    expect(view.container.textContent).toBe('in')
    expect(getToken()).toBe(jwt(B))
    expect(auth!.employeeId).toBe(B)
    // Nothing removed for a 401 the person holding the phone did not see (a server-wide refusal would empty the list).
    expect(auth!.profiles.map((p) => p.employeeId)).toEqual([A, B])
  })

  it('A’s late 401, answered after the switch to B: B is not signed out', async () => {
    saveProfiles(A, B)
    setToken(jwt(A))
    const view = mount()
    dead.add(jwt(A))
    during = () => {
      during = null
      setToken(jwt(B)) // the switch lands while A's request is on its way
    }

    await act(async () => { await apiRequest('/api/attendance/me') })

    expect(getToken()).toBe(jwt(B))
    expect(view.container.textContent).toBe('in')
    expect(localStorage.getItem('attendanceqr.profiles')).toContain(jwt(A))
  })

  it('the active session’s own 401 still ends it — to the login screen; its saved row stays, as in production', async () => {
    saveProfiles(A, B)
    setToken(jwt(B))
    const view = mount()
    dead.add(jwt(B))

    await act(async () => { await apiRequest('/api/attendance/me') })

    expect(getToken()).toBeNull()
    expect(view.container.textContent).toBe('login')
    // Kept: the server also answers 401 for states that end (a suspended company, a deactivated account), and the
    // row is how the person gets back in with one tap. Nothing else on the list changes either.
    const left = JSON.parse(localStorage.getItem('attendanceqr.profiles') ?? '[]') as { employeeId: string }[]
    expect(left.map((p) => p.employeeId)).toEqual([A, B])
  })

  it('a row re-added since with a new token is untouched by the old token’s late 401, and B stays signed in', async () => {
    const oldA = jwt(A)
    const newA = `${jwt(A)}2` // a different token for the same person: a PIN changed, the profile added again
    localStorage.setItem('attendanceqr.profiles', JSON.stringify([{ employeeId: A, name: A, token: newA, addedAtMs: 1 }]))
    setToken(jwt(B))
    mount()
    dead.add(oldA)

    // A request sent while A was still active with the OLD token; the phone switched to B before the 401 came back.
    setToken(oldA)
    during = () => {
      during = null
      setToken(jwt(B))
    }
    await act(async () => { await apiRequest('/api/attendance/me') })

    const left = JSON.parse(localStorage.getItem('attendanceqr.profiles') ?? '[]') as { token: string }[]
    expect(left.map((p) => p.token)).toEqual([newA])
    expect(getToken()).toBe(jwt(B))
  })
})

describe('a switch made while a scan of the person leaving is still on its way', () => {
  // jsdom cannot load a page: the reload at the end of each switch prints «Not implemented: navigation» and does nothing.
  it('nothing changes until the scan has ended — not the token, not the account on screen — and the app is covered', () => {
    saveProfiles(A, B)
    setToken(jwt(A))
    const view = mount()
    const release = holdReloads()
    try {
      act(() => auth!.switchProfile(B))

      // Still wholly A's: a visit captured now, an avatar saved, a sign-out — all A's, with A's token, as they should be.
      expect(getToken()).toBe(jwt(A))
      expect(auth!.employeeId).toBe(A)
      // And nobody can tap any of it: the whole app is under a cover that says what is happening.
      const cover = view.getByRole('alertdialog')
      expect(cover.textContent).toContain(`${B} hesabına keçilir`)
      expect(document.activeElement).toBe(cover)
    } finally {
      // The scan ends: B's token goes in, and the reload follows (switchReload.test).
      act(() => release())
    }
    expect(getToken()).toBe(jwt(B))
  })

  it('with nothing under way: B’s token at once and no cover, as it always was — the control', () => {
    saveProfiles(A, B)
    setToken(jwt(A))
    const view = mount()

    act(() => auth!.switchProfile(B))

    expect(getToken()).toBe(jwt(B))
    expect(view.queryByRole('alertdialog')).toBeNull()
  })
})
