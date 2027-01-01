// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { net, OK, resetNetwork } from './fakeNetwork'
import { LocationsPage } from './LocationsPage'

/** The branches: what a row's menu did, or could not do, is said even though the form is closed. */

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
// The map needs a real browser.
vi.mock('../../components/LocationMapPicker', () => ({ LocationMapPicker: () => null }))

let scrolledTo: ReturnType<typeof vi.fn>
beforeEach(() => {
  scrolledTo = vi.fn()
  vi.stubGlobal('scrollTo', scrolledTo)
  vi.spyOn(window, 'confirm').mockReturnValue(true)
  net.routes = {
    'GET /api/admin/schedules': OK([]),
    'GET /api/admin/locations': OK([{
      id: 'b1', name: 'Park', latitude: 40.4, longitude: 49.8, radiusMeters: 150, shiftStart: '09:00', shiftEnd: '18:00',
      lateThresholdMinutes: 15, workDaysMask: 126, qrlessCheckIn: false, requireGeofence: true, isActive: true,
      headcount: null, presenceCheckEveryHours: null,
    }]),
  }
})
afterEach(() => {
  cleanup()
  resetNetwork()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

const click = (el: Element) => act(async () => { fireEvent.click(el) })

async function chooseInMenu(item: string) {
  render(<MemoryRouter><LocationsPage /></MemoryRouter>)
  await screen.findByText('Park')
  await click(screen.getByRole('button', { name: 'Digər əməliyyatlar' }))
  await click(screen.getAllByRole('menuitem').find((b) => b.textContent === item)!)
}

describe('a branch’s row menu, with the form closed', () => {
  it('says why a branch was not deleted, and names the button that is there', async () => {
    net.routes['DELETE /api/admin/locations/b1'] = { status: 409, data: { error: 'LocationInUse', historyCount: 5 } }
    await chooseInMenu('Sil')
    const reason = screen.queryByText(/5 davamiyyət qeydi var/)
    expect(reason).toBeTruthy()
    expect(reason!.textContent).toContain('«Deaktiv et»')
  })

  it('says that a branch was switched off', async () => {
    net.routes['POST /api/admin/locations/b1/active'] = OK({ id: 'b1' })
    net.routes['PUT /api/admin/locations/b1/active'] = OK({ id: 'b1' })
    await chooseInMenu('Deaktiv et')
    expect(screen.queryByText('Filial deaktiv edildi')).toBeTruthy()
  })

  it('says so when the connection dropped, and the row can be used again', async () => {
    net.routes['DELETE /api/admin/locations/b1'] = 'drop'
    await chooseInMenu('Sil')
    expect(screen.queryByText('Silinmədi')).toBeTruthy()
    await click(screen.getByRole('button', { name: 'Digər əməliyyatlar' }))
    const again = screen.getAllByRole('menuitem').find((b) => b.textContent === 'Sil') as HTMLButtonElement
    expect(again.disabled).toBe(false)
  })
})

describe('«Redaktə» from a low row', () => {
  it('scrolls to the top, where the form is', async () => {
    await chooseInMenu('Redaktə')
    expect(screen.getByText('Filialı redaktə et')).toBeTruthy()
    expect(scrolledTo).toHaveBeenCalledWith({ top: 0, behavior: 'smooth' })
  })
})
