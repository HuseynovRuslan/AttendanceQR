// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { NotificationBell } from '../../components/NotificationBell'
import { BillingPage } from './BillingPage'
import { BirthdaysPage } from './BirthdaysPage'
import { heldAnswer, net, OK, resetNetwork, type Answer } from './fakeNetwork'
import { PinResetsPage } from './PinResetsPage'
import { TasksPage } from './TasksPage'
import { VoteResultsPage } from './VoteResultsPage'

/** The small pages: what could not be done is said, a button never stays busy, and a late answer is left out. */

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
vi.mock('../../lib/notificationHub', () => ({ subscribeLive: () => () => {} }))
vi.mock('./VoteCampaignCard', () => ({ VoteCampaignCard: () => null }))

const click = (el: Element) => act(async () => { fireEvent.click(el) })
const FAILURES: [string, Answer | 'drop'][] = [
  ['the server refused', { status: 500, data: null }],
  ['the connection dropped', 'drop'],
]

beforeEach(resetNetwork)
afterEach(() => { cleanup(); resetNetwork(); vi.useRealTimers() })

describe('tasks', () => {
  const task = { id: 't1', title: 'Kağız al', isDone: false, isImportant: false, dueDate: null, by: 'A', at: '2026-12-30T08:00:00Z', assignedToEmployeeId: null, assignedToName: null }
  beforeEach(() => { net.routes = { 'GET /api/tasks': OK([task]), 'GET /api/tasks/assignable': OK([]) } })

  it.each(FAILURES)('%s: a new task that was not saved is said, and its text stays', async (_why, answer) => {
    net.routes['POST /api/tasks'] = answer
    render(<MemoryRouter><TasksPage /></MemoryRouter>)
    const field = await screen.findByPlaceholderText('Tapşırıq əlavə et') as HTMLInputElement
    fireEvent.change(field, { target: { value: 'Su sifariş et' } })
    await click(screen.getByRole('button', { name: 'Əlavə et' }))
    expect(screen.queryByText(/Tapşırıq əlavə edilmədi/)).toBeTruthy()
    expect(field.value).toBe('Su sifariş et')
    expect((screen.getByRole('button', { name: 'Əlavə et' }) as HTMLButtonElement).disabled).toBe(false)
  })

  it.each(FAILURES)('%s: a tick that was not saved is taken back and said', async (_why, answer) => {
    net.routes['POST /api/tasks/t1/toggle'] = answer
    const { container } = render(<MemoryRouter><TasksPage /></MemoryRouter>)
    await screen.findByText('Kağız al')
    await click(container.querySelector('.tdx-check')!)
    expect(screen.queryByText(/Dəyişiklik yadda saxlanmadı/)).toBeTruthy()
    expect(net.calls.filter((c) => c.method === 'GET' && c.path === '/api/tasks').length).toBe(2)
  })
})

describe('PIN requests', () => {
  beforeEach(() => {
    net.routes = {
      'GET /api/admin/pin-resets': OK([{ requestId: 'r1', employeeId: 'a', employeeName: 'Zaur Əliyev', phoneNumber: null, email: null, requestedAtUtc: '2026-12-30T08:00:00Z' }]),
    }
  })
  it.each(FAILURES)('%s: a PIN that was not reset is said, and the button can be used again', async (_why, answer) => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    net.routes['POST /api/admin/pin-resets/r1/resolve'] = answer
    render(<MemoryRouter><PinResetsPage /></MemoryRouter>)
    const button = await screen.findByRole('button', { name: /PIN sıfırla/ }) as HTMLButtonElement
    await click(button)
    expect(screen.queryByText('PIN sıfırlanmadı')).toBeTruthy()
    expect(button.disabled).toBe(false)
    // The list is read again every half a minute: the message is not about the list and stays.
    await act(async () => { await vi.advanceTimersByTimeAsync(30_000) })
    expect(net.calls.filter((c) => c.path === '/api/admin/pin-resets').length).toBe(2)
    expect(screen.queryByText('PIN sıfırlanmadı')).toBeTruthy()
  })
})

describe('votes', () => {
  const results = (name: string) => OK({ open: true, winners: [], branches: [{ locationId: 'b', locationName: 'Baş ofis', results: [{ employeeId: 'a', fullName: name, votes: 3 }] }] })

  it('leaves out the answer for a month that is no longer chosen', async () => {
    const slow = heldAnswer()
    net.routes['GET /api/vote/results'] = slow.promise
    render(<MemoryRouter><VoteResultsPage /></MemoryRouter>)
    net.routes['GET /api/vote/results'] = results('Keçən ayın adamı')
    await click(screen.getByText('Keçən ay'))
    await screen.findByText('Keçən ayın adamı')
    await act(async () => { slow.release(results('Bu ayın adamı')) })
    expect(screen.queryByText('Bu ayın adamı')).toBeNull()
    expect(screen.queryByText('Keçən ayın adamı')).toBeTruthy()
  })

  it.each(FAILURES)('%s: does not say that nobody voted', async (_why, answer) => {
    net.routes['GET /api/vote/results'] = answer
    render(<MemoryRouter><VoteResultsPage /></MemoryRouter>)
    await act(async () => {})
    expect(screen.queryByText(/Hələ səs verilməyib/)).toBeNull()
    expect(screen.queryByText(/yüklənmədi/)).toBeTruthy()
  })
})

describe('a dropped connection does not leave the page waiting', () => {
  it('birthdays', async () => {
    net.routes['GET /api/admin/birthdays'] = 'drop'
    render(<MemoryRouter><BirthdaysPage /></MemoryRouter>)
    await act(async () => {})
    expect(document.body.textContent).toMatch(/yenidən|yüklənmədi|alınmadı|gəlmədi/i)
  })
  it('the package', async () => {
    net.routes['GET /api/tenant/billing'] = 'drop'
    render(<MemoryRouter><BillingPage /></MemoryRouter>)
    await act(async () => {})
    expect(screen.queryByText('Məlumat yüklənmədi')).toBeTruthy()
  })
})

describe('the bell', () => {
  it.each(FAILURES)('%s: says that the list did not come, and asks again when it is opened again', async (_why, answer) => {
    net.routes = { 'GET /api/notifications/unread-count': OK({ unread: 3 }), 'GET /api/notifications': answer }
    render(<MemoryRouter><NotificationBell actionItems={false} /></MemoryRouter>)
    const bell = await screen.findByRole('button', { name: /3 yeni/ })
    await click(bell)
    expect(screen.queryByText('Yüklənir…')).toBeNull()
    expect(screen.queryByText(/Bildirişlər yüklənmədi/)).toBeTruthy()
    net.routes['GET /api/notifications'] = OK({ items: [], nextCursor: null })
    await click(bell)
    await click(bell)
    expect(screen.queryByText(/Bildirişlər yüklənmədi/)).toBeNull()
  })
})
