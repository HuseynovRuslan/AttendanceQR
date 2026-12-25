// @vitest-environment jsdom
// The iPhone app is the employee app only (P-071). An Admin or a Manager signs in there too, and lands on the employee
// screens: whatever address the app is opened at — the menu, a typed or stale link, the return from the login screen,
// an account switch (roleHome) — the admin panel, the group console and the kiosk lead to /home, and /home never leads
// back to them. A support (impersonation) session stops on its notice instead of bouncing between /home and /admin.
// The real App routes; only the screens themselves and the background helpers are stand-ins.
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter, Outlet, useLocation } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const world = vi.hoisted(() => ({
  platform: 'ios' as 'web' | 'ios', role: 'Admin' as 'Admin' | 'Manager' | 'Employee',
  mustChangePin: false, saveToken: vi.fn(), switchProfile: vi.fn(),
}))
vi.mock('@capacitor/core', async (original) => ({
  ...(await original<typeof import('@capacitor/core')>()),
  Capacitor: { isNativePlatform: () => world.platform !== 'web', getPlatform: () => world.platform },
}))
vi.mock('./auth/AuthContext', () => ({
  useAuth: () => ({ isAuthenticated: true, ...world, employeeId: 'synthetic', profiles: [] }),
}))
vi.mock('./pages/ScanPage', () => ({ ScanPage: () => <p>scan-camera</p> }))
vi.mock('./pages/SiteVisitPage', () => ({ SiteVisitPage: () => <p>visit-camera</p> }))
vi.mock('./pages/HomePage', () => ({ HomePage: () => <p>employee-home</p> }))
vi.mock('./pages/EmployeeLayout', () => ({ EmployeeLayout: () => <Outlet /> }))
vi.mock('./pages/admin/AdminLayout', () => ({ AdminLayout: () => <p>admin-panel</p> }))
vi.mock('./components/ImpersonationBanner', () => ({ ImpersonationBanner: () => null }))
vi.mock('./components/EndedSessionNotice', () => ({ EndedSessionNotice: () => null }))
vi.mock('./components/ForegroundPushBanner', () => ({ ForegroundPushBanner: () => null }))
vi.mock('./lib/useAppUpdate', () => ({ useAppUpdate: () => null }))
vi.mock('./lib/scannerModule', () => ({ loadScannerModule: async () => ({}) }))
vi.mock('./lib/offlineSync', async (original) => ({
  ...(await original<typeof import('./lib/offlineSync')>()),
  startOfflineSync: () => () => {},
}))
vi.mock('./lib/siteVisits', async (original) => ({
  ...(await original<typeof import('./lib/siteVisits')>()),
  startSiteVisitSync: () => () => {},
}))

import App from './App'
import { AccountSwitcherSheet } from './components/AccountSwitcherSheet'
import { FACE_CONSENT_TEXT, rememberFaceConsent } from './lib/faceConsent'

let at = ''
function Where() {
  at = useLocation().pathname
  return null
}

async function open(path: string) {
  render(
    <MemoryRouter initialEntries={[path]}>
      <App />
      <Where />
    </MemoryRouter>,
  )
  await act(async () => { await Promise.resolve() })
}

beforeEach(() => {
  world.platform = 'ios'
  world.role = 'Admin'
  world.mustChangePin = false
  world.saveToken.mockClear()
  world.switchProfile.mockClear()
  at = ''
  localStorage.clear()
  vi.stubGlobal('fetch', vi.fn(async () => { throw new TypeError('no network in this test') }))
})
afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  localStorage.clear()
})

describe('an Admin or a Manager in the iPhone app', () => {
  for (const role of ['Admin', 'Manager'] as const) {
    it(`${role}: every web-only address lands on the employee home`, async () => {
      world.role = role
      for (const path of ['/admin', '/admin/employees', '/ADMIN/leaves', '/%61dmin', '//admin', '/hq', '/kiosk/abc', '/prototip/tesdiq']) {
        await open(path)
        expect(at, path).toBe('/home')
        expect(screen.getByText('employee-home')).toBeTruthy()
        expect(screen.queryByText('admin-panel')).toBeNull()
        cleanup()
      }
    })

    it(`${role}: the address after sign-in (/) and an unknown one go to /home, not /admin`, async () => {
      world.role = role
      for (const path of ['/', '/no-such-screen']) {
        await open(path)
        expect(at, path).toBe('/home')
        cleanup()
      }
    })
  }
})

describe('employee access on iOS', () => {
  it('keeps a temporary PIN on /set-pin even after a stale admin link', async () => {
    world.mustChangePin = true
    await open('/admin/employees')
    expect(at).toBe('/set-pin')
    expect(screen.queryByText('admin-panel')).toBeNull()
  })

  it('activates an invited employee without a camera and opens the employee home', async () => {
    localStorage.setItem('attendanceqr.device', 'synthetic-device')
    const api = vi.fn(async () => Response.json({ token: 'synthetic-session' }))
    vi.stubGlobal('fetch', api)
    await open('/activate?token=synthetic-invite')
    for (const input of document.querySelectorAll('input[type="password"]')) {
      fireEvent.change(input, { target: { value: '5273' } })
    }
    fireEvent.click(screen.getByRole('button', { name: 'Aktivləşdir' }))
    expect(await screen.findByText('employee-home')).toBeTruthy()
    expect(api).toHaveBeenCalledWith(expect.stringMatching(/\/api\/auth\/activate$/), expect.objectContaining({ method: 'POST' }))
    expect(world.saveToken).toHaveBeenCalledWith('synthetic-session')
    expect(at).toBe('/home')
  })

  it('adds a Manager through app-login and reads the new profile with the new token', async () => {
    localStorage.setItem('attendanceqr.jwt', 'existing-session')
    const token = `x.${btoa(JSON.stringify({ sub: 'second', role: 'Manager' }))}.x`
    const requests: [string, string | null][] = []
    vi.stubGlobal('fetch', async (url: string, init: RequestInit) => {
      const path = new URL(url).pathname
      requests.push([path, new Headers(init.headers).get('Authorization')])
      return Response.json(path === '/api/auth/app-login' ? { token } : { fullName: 'Sınaq' })
    })
    render(<MemoryRouter><AccountSwitcherSheet onClose={() => {}} /></MemoryRouter>)
    fireEvent.click(screen.getByRole('button', { name: 'Hesab əlavə et' }))
    fireEvent.change(screen.getByPlaceholderText('0XX XXX XX XX'), { target: { value: '0501111111' } })
    for (const [i, digit] of [...'5273'].entries()) {
      fireEvent.change(screen.getByLabelText(`PIN ${i + 1}`), { target: { value: digit } })
    }
    fireEvent.click(screen.getByRole('button', { name: 'Əlavə et' }))
    await waitFor(() => expect(world.switchProfile).toHaveBeenCalledWith('second'))
    expect(requests).toEqual([['/api/auth/app-login', null], ['/api/attendance/me/profile', `Bearer ${token}`]])
  })
})

describe('a support (impersonation) session opened in the iPhone app', () => {
  it('stops on its notice: no redirect to /admin, no loop back to /home', async () => {
    localStorage.setItem('attendanceqr.jwt.super', 'synthetic-operator')
    localStorage.setItem('attendanceqr.impersonation', JSON.stringify({ tenantName: 'T', adminName: 'O' }))
    await open('/home')
    expect(at).toBe('/home')
    expect(screen.getByRole('alert').textContent).toContain('Bu dəstək sessiyası iPhone tətbiqində açılmır')
    expect(screen.queryByText('employee-home')).toBeNull()
  })
})

describe('the same addresses on the web — the control', () => {
  it('an Admin opening /admin stays in the admin panel', async () => {
    world.platform = 'web'
    await open('/admin/employees')
    expect(at).toBe('/admin/employees')
    expect(await screen.findByText('admin-panel')).toBeTruthy()
  })

  it('a support session on an employee screen is sent to /admin, as before', async () => {
    world.platform = 'web'
    localStorage.setItem('attendanceqr.jwt.super', 'synthetic-operator')
    localStorage.setItem('attendanceqr.impersonation', JSON.stringify({ tenantName: 'T', adminName: 'O' }))
    await open('/home')
    expect(at.startsWith('/admin')).toBe(true)
  })
})

describe('the AI helper, whose chat goes to OpenAI', () => {
  const HELPER = 'Süni intellekt köməkçisi'
  // The menu asks the server for the profile, the totals and the device: here it is told that it has none.
  beforeEach(() => {
    vi.stubGlobal('fetch', vi.fn(async () => Response.json({}, { status: 404 })))
    HTMLElement.prototype.scrollIntoView = vi.fn() // jsdom has none, and the chat scrolls to its last line
  })
  afterEach(() => { Reflect.deleteProperty(HTMLElement.prototype, 'scrollIntoView') })

  it('is nowhere in the iPhone app: no row in the menu, and its address leads to the employee home', async () => {
    for (const role of ['Employee', 'Admin'] as const) {
      world.role = role
      await open('/menu')
      expect(screen.getByText('Məlumatlarınız / məxfilik')).toBeTruthy() // the menu itself is up
      expect(screen.queryByText(HELPER)).toBeNull()
      expect(document.querySelector('a[href="/help"]')).toBeNull()
      cleanup()
      for (const path of ['/help', '/HELP', '/%68elp', '/help/']) {
        await open(path)
        expect(at, path).toBe('/home')
        expect(screen.getByText('employee-home')).toBeTruthy()
        cleanup()
      }
    }
  })

  it('stays on the website, in the menu and at its address', async () => {
    world.platform = 'web'
    world.role = 'Employee'
    await open('/menu')
    expect(screen.getByText(HELPER).closest('a')?.getAttribute('href')).toBe('/help')
    cleanup()
    await open('/help')
    expect(at).toBe('/help')
    expect(screen.getByText(HELPER)).toBeTruthy()
  })
})

describe('the question on face comparison stands before every screen that takes a selfie', () => {
  const none = { faceConsent: 'none' as const, faceConsentText: FACE_CONSENT_TEXT, photoRequired: true }

  for (const [path, camera] of [['/scan', 'scan-camera'], ['/site-visits', 'visit-camera']] as const) {
    it(`${path}: in the iPhone app no camera screen exists until it is answered, and either answer leads to it`, async () => {
      for (const button of ['Razıyam', 'Razı deyiləm']) {
        rememberFaceConsent('synthetic', none)
        await open(path)
        expect(screen.queryByText(camera)).toBeNull()
        // The answer cannot be sent (no network here): the scan goes on all the same.
        fireEvent.click(screen.getByRole('button', { name: button }))
        expect(await screen.findByText(camera)).toBeTruthy()
        cleanup()
      }
    })

    it(`${path}: on the website nothing is asked`, async () => {
      world.platform = 'web'
      rememberFaceConsent('synthetic', none)
      await open(path)
      expect(await screen.findByText(camera)).toBeTruthy()
    })
  }

  it('the answer can be seen and changed under the profile', async () => {
    await open('/menu/face-consent')
    expect(at).toBe('/menu/face-consent')
    expect(await screen.findByRole('heading', { name: 'Üz müqayisəsi' })).toBeTruthy()
  })
})
