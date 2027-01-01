// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { Link, MemoryRouter, Route, Routes } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { EmployeeProfilePage } from './EmployeeProfilePage'
import { net, OK, resetNetwork } from './fakeNetwork'

/** One person's card: what belongs to them leaves with them, and a dropped connection is not «İşçi tapılmadı». */

vi.mock('../../auth/AuthContext', () => ({
  useAuth: () => ({
    token: 't', isAuthenticated: true, role: 'Admin', employeeId: 'me', email: 'sinaq@test.local',
    mustChangePin: false, saveToken: () => {}, logout: () => {}, profiles: [], switchProfile: () => {},
  }),
}))
vi.mock('../../api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../api/client')>()),
  apiRequest: (await import('./fakeNetwork')).fakeApiRequest,
}))

const person = (id: string, fullName: string) => OK({
  id, fullName, role: 'Employee', position: 'Bağban', locationName: 'Park', isActive: true, activated: true, hasDevice: false,
  createdAtUtc: '2026-01-01T00:00:00Z',
})

beforeEach(() => {
  net.routes = {
    'GET /api/admin/employees/a': person('a', 'Zaur Əliyev'),
    'GET /api/admin/employees/b': person('b', 'Aynur Həsənova'),
    'GET /api/attendance/employee/a': OK([]),
    'GET /api/attendance/employee/b': OK([]),
    'GET /api/admin/device-bindings': OK([]),
  }
})
afterEach(() => { cleanup(); resetNetwork() })

/** The card of «a», and a link to the card of «b» beside it — the bell's list goes from card to card the same way. */
function renderCard() {
  render(
    <MemoryRouter initialEntries={['/admin/employees/a']}>
      <Link to="/admin/employees/b">o biri işçi</Link>
      <Routes><Route path="/admin/employees/:id" element={<EmployeeProfilePage />} /></Routes>
    </MemoryRouter>,
  )
}

const click = (el: Element) => act(async () => { fireEvent.click(el) })

describe('from one person’s card to another’s', () => {
  it('does not leave the first person’s new PIN on the second person’s card', async () => {
    net.routes['POST /api/admin/employees/a/reset-pin'] = OK({ tempPin: '4821' })
    renderCard()
    await click(await screen.findByRole('button', { name: 'PIN sıfırla' }))
    expect(screen.getByText('4821')).toBeTruthy()

    await click(screen.getByText('o biri işçi'))
    expect(await screen.findByText('Aynur Həsənova')).toBeTruthy()
    expect(screen.queryByText('4821')).toBeNull()
  })
})

describe('a dropped connection', () => {
  it('while the card loads: says so, and loads it on another try', async () => {
    net.routes['GET /api/admin/employees/a'] = 'drop'
    renderCard()
    expect(await screen.findByText('İşçi məlumatı gəlmədi — əlaqəni yoxlayın.')).toBeTruthy()
    expect(screen.queryByText('İşçi tapılmadı.')).toBeNull()

    net.routes['GET /api/admin/employees/a'] = person('a', 'Zaur Əliyev')
    await click(screen.getByRole('button', { name: 'Yenidən yüklə' }))
    expect(await screen.findByText('Zaur Əliyev')).toBeTruthy()
  })

  it('while a phone is taken off: says so, and the button works again', async () => {
    vi.spyOn(window, 'confirm').mockReturnValue(true)
    net.routes['GET /api/admin/device-bindings'] = OK([{
      id: 'd1', employeeId: 'a', employeeName: 'Zaur Əliyev', deviceLabel: 'iPhone', boundVia: 'Activation',
      boundAtUtc: '2026-01-01T00:00:00Z', lastSeenAtUtc: '2026-01-02T00:00:00Z',
    }])
    net.routes['POST /api/admin/device-bindings/d1/revoke'] = 'drop'
    renderCard()
    const revoke = await screen.findByRole('button', { name: /Ləğv et/ })
    await click(revoke)
    expect(screen.queryByText('Cihaz ləğv edilmədi')).toBeTruthy()
    expect((screen.getByRole('button', { name: /Ləğv et/ }) as HTMLButtonElement).disabled).toBe(false)
  })
})
