// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { DeviceChangesPage } from './DeviceChangesPage'
import { net, OK, resetNetwork, type Answer } from './fakeNetwork'

/** A request to change a phone: a decision that did not go through is said, and stays said after the list is read again. */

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

beforeEach(() => {
  net.routes = {
    'GET /api/admin/device-change/pending': OK([{
      requestId: 'r1', employeeId: 'a', employeeName: 'Zaur Əliyev', currentDeviceFingerprint: 'old', newDeviceFingerprint: 'new',
      requestedAtUtc: '2026-12-30T08:00:00Z', autoBindLimitReached: false, recentNewDevices: 0,
    }]),
    'GET /api/admin/device-bindings': OK([]),
    'GET /api/admin/device-bindings/shared': OK([]),
  }
})
afterEach(() => { cleanup(); resetNetwork() })

const click = (el: Element) => act(async () => { fireEvent.click(el) })

describe('a decision that did not go through', () => {
  it.each<[string, Answer | 'drop']>([
    ['the server refused', { status: 500, data: null }],
    ['the connection dropped', 'drop'],
  ])('%s: says so, and the buttons can be used again', async (_why, answer) => {
    net.routes['POST /api/admin/device-change/r1/approve'] = answer
    render(<MemoryRouter><DeviceChangesPage /></MemoryRouter>)
    await click(await screen.findByRole('button', { name: /Təsdiqlə/ }))
    // The list was read again in between, and that answer was fine.
    expect(net.calls.filter((c) => c.path === '/api/admin/device-change/pending').length).toBeGreaterThan(1)
    expect(screen.queryByText('Təsdiq alınmadı')).toBeTruthy()
    expect((screen.getByRole('button', { name: /Təsdiqlə/ }) as HTMLButtonElement).disabled).toBe(false)
  })
})
