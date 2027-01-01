// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import type { ReactElement } from 'react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { AssignRoleDrawer } from '../../components/AssignRoleDrawer'
import { LeaveForm } from '../../components/LeaveForm'
import { AccessPage } from './AccessPage'
import { AnnouncementsPage } from './AnnouncementsPage'
import { heldAnswer, net, OK, resetNetwork, type Answer } from './fakeNetwork'
import { LeavesPage } from './LeavesPage'
import { NonWorkingDaysPage } from './NonWorkingDaysPage'
import { NotificationCenterPage } from './NotificationCenterPage'
import { PositionsPage } from './PositionsPage'
import { ShiftOverridesCard } from './ShiftOverridesCard'

/**
 * The small list pages: «yoxdur» only when the server said so, «edildi» only when it was done, and of two answers that
 * cross on the way the later question wins.
 */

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

const show = (page: ReactElement) => render(<MemoryRouter>{page}</MemoryRouter>)
const click = (el: Element) => act(async () => { fireEvent.click(el) })
const type = (el: Element, value: string) => fireEvent.change(el, { target: { value } })

const NOT_LOADED = 'Siyahı yüklənmədi — səhifəni yeniləyin.'
const NOT_ALLOWED = 'Bu siyahıya icazəniz yoxdur — lazımdırsa, şirkətin adminindən xahiş edin.'

beforeEach(resetNetwork)
afterEach(() => { cleanup(); vi.restoreAllMocks() })

describe('a list that did not come', () => {
  const pages: [string, string, ReactElement, string | null][] = [
    ['Qeyri-iş günləri', 'GET /api/admin/non-working-days', <NonWorkingDaysPage />, null],
    ['Vəzifələr', 'GET /api/admin/positions', <PositionsPage />, null],
    ['Növbə əvəzləmələri', 'GET /api/admin/shift-overrides/employee/e1', <ShiftOverridesCard employeeId="e1" />, null],
    ['Səlahiyyətlər · Təyinatlar', 'GET /api/admin/access/assignments', <AccessPage />, null],
    ['Səlahiyyətlər · Rollar', 'GET /api/admin/access/roles', <AccessPage />, 'Rollar'],
    ['Səlahiyyətlər · Strukturlar', 'GET /api/admin/structures', <AccessPage />, 'Strukturlar'],
  ]
  const answers: [string, Answer | 'drop', string][] = [
    ['refused', { status: 403, data: { error: 'Forbidden' } }, NOT_ALLOWED],
    ['dropped', 'drop', NOT_LOADED],
  ]
  const cases = pages.flatMap(([name, path, page, tab]) =>
    answers.map(([how, answer, text]) => [name, how, path, answer, page, tab, text] as const))

  it.each(cases)('«%s» (%s) says so, not that it is empty', async (_name, _how, path, answer, page, tab, text) => {
    net.routes[path] = answer
    show(page)
    if (tab) await click(screen.getByRole('tab', { name: tab }))
    expect(await screen.findByText(text)).toBeTruthy()
    expect(screen.queryByText(/^Hələ /)).toBeNull()
    expect(screen.queryByText('Yüklənir…')).toBeNull()
  })

  it.each([
    ['Qeyri-iş günləri', 'GET /api/admin/non-working-days', <NonWorkingDaysPage />, 'Hələ qeyri-iş günü yoxdur'],
    ['Məzuniyyətlər', 'GET /api/admin/leaves', <LeavesPage />, 'Qeyd yoxdur'],
  ])('«%s» does not say it is empty before the answer is here', async (_name, path, page, emptyText) => {
    const list = heldAnswer()
    net.routes[path] = list.promise
    show(page)
    expect(screen.getByText('Yüklənir…')).toBeTruthy()
    expect(screen.queryByText(emptyText)).toBeNull()

    await act(async () => { list.release(OK([])) })
    expect(await screen.findByText(emptyText)).toBeTruthy()
    expect(screen.queryByText('Yüklənir…')).toBeNull()
  })
})

describe('an action that did not go through', () => {
  const announcement = {
    id: 'a1', title: null, message: 'Sabah iclas var', audience: 'All', isActive: true, recipientCount: 0,
    createdAtUtc: '2026-12-30T08:00:00Z', scheduledForUtc: null,
  }

  it('asks before an announcement is deleted', async () => {
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false)
    net.routes['GET /api/admin/announcements'] = OK([announcement])
    show(<AnnouncementsPage />)
    await click(await screen.findByRole('button', { name: 'Sil' }))
    expect(confirm).toHaveBeenCalledOnce()
    expect(net.calls.some((c) => c.method === 'DELETE')).toBe(false)
  })

  it.each([
    ['Sil', 'DELETE /api/admin/announcements/a1', 'Elan silinmədi'],
    ['Söndür', 'POST /api/admin/announcements/a1/retire', 'Elan söndürülmədi'],
  ])('«%s» on an announcement says when it failed', async (button, path, text) => {
    vi.spyOn(window, 'confirm').mockReturnValue(true)
    net.routes['GET /api/admin/announcements'] = OK([announcement])
    net.routes[path] = { status: 500, data: null }
    show(<AnnouncementsPage />)
    await click(await screen.findByRole('button', { name: button }))
    expect(await screen.findByText(text)).toBeTruthy()
  })

  it('a job title the server refused is not called added', async () => {
    net.routes['GET /api/admin/positions'] = OK([{ id: null, name: 'Bağban', count: 2, inCatalogue: false }])
    net.routes['POST /api/admin/positions/adopt'] = { status: 500, data: null }
    show(<PositionsPage />)
    await click(await screen.findByRole('button', { name: 'Siyahıya əlavə et' }))
    expect(await screen.findByText('Əlavə edilmədi')).toBeTruthy()
    expect(screen.queryByText('«Bağban» siyahıya əlavə edildi')).toBeNull()
  })

  it('a holiday whose save dropped says so, and the button works again', async () => {
    net.routes['GET /api/admin/non-working-days'] = OK([])
    net.routes['POST /api/admin/non-working-days'] = 'drop'
    const { container } = show(<NonWorkingDaysPage />)
    type(container.querySelector('input[type="date"]')!, '2027-03-20')
    type(screen.getByPlaceholderText('məs. Novruz bayramı'), 'Novruz bayramı')
    await click(screen.getByRole('button', { name: 'Əlavə et' }))
    expect(await screen.findByText('Yadda saxlanmadı')).toBeTruthy()
    expect((screen.getByRole('button', { name: 'Əlavə et' }) as HTMLButtonElement).disabled).toBe(false)
  })
})

describe('two answers that cross', () => {
  const line = (id: string) => ({
    id, typeKey: 'attendance.check_in', title: 'İşçi giriş etdi', body: `${id} işə giriş etdi.`, subjectEmployeeId: 'e1',
    subjectName: id, locationId: 'b1', branchName: 'Ramana', occurredAtUtc: '2026-12-30T05:02:00Z', wasOffline: false,
    minutes: null, url: null, createdAtUtc: '2026-12-30T05:02:00Z', readAtUtc: null,
  })
  const page = (id: string, nextCursor: string | null = null) => OK({ items: [line(id)], nextCursor })

  it('notifications: older rows asked under the previous filter are not added to the new one', async () => {
    net.routes['GET /api/notifications'] = page('Əliyev Elvin', 'c1')
    show(<NotificationCenterPage />)
    await screen.findByText(/Əliyev Elvin işə giriş etdi/)

    const older = heldAnswer()
    net.routes['GET /api/notifications'] = older.promise
    await click(screen.getByRole('button', { name: /Daha/ }))
    net.routes['GET /api/notifications'] = page('Quliyeva Aynur', 'c2')
    await click(screen.getByRole('button', { name: 'Gecikmə' }))
    await screen.findByText(/Quliyeva Aynur işə giriş etdi/)

    await act(async () => { older.release(page('Köhnə Sətir')) })
    expect(screen.queryByText(/Köhnə Sətir/)).toBeNull()
    expect((screen.getByRole('button', { name: /Daha/ }) as HTMLButtonElement).disabled).toBe(false)
  })

  it('notifications: older rows are not asked for while the new filter’s first page is on its way', async () => {
    net.routes['GET /api/notifications'] = page('Əliyev Elvin', 'c1')
    show(<NotificationCenterPage />)
    await screen.findByText(/Əliyev Elvin işə giriş etdi/)

    net.routes['GET /api/notifications'] = heldAnswer().promise
    await click(screen.getByRole('button', { name: 'Gecikmə' }))
    await click(screen.getByRole('button', { name: 'Daha çox göstər' }))
    // The cursor on screen is still the previous filter's: with the new filter it would leave a gap in the list.
    expect(net.calls.some((c) => c.path.includes('cursor=c1'))).toBe(false)
  })

  it('notifications: the list is the last chosen filter’s, whichever answer comes last', async () => {
    const all = heldAnswer()
    net.routes['GET /api/notifications'] = all.promise
    show(<NotificationCenterPage />)
    net.routes['GET /api/notifications'] = page('Quliyeva Aynur')
    await click(screen.getByRole('button', { name: 'Gecikmə' }))
    await screen.findByText(/Quliyeva Aynur işə giriş etdi/)

    await act(async () => { all.release(page('Əliyev Elvin')) })
    expect(screen.queryByText(/Əliyev Elvin/)).toBeNull()
  })

  it('giving a role: the people shown are for the text that is in the box', async () => {
    const forAy = heldAnswer()
    net.routes['GET /api/admin/access/people'] = forAy.promise
    show(<AssignRoleDrawer onClose={() => {}} onDone={() => {}} />)
    const box = screen.getByPlaceholderText(/Ad və ya telefon/)
    const waitForSearch = () => act(async () => { await new Promise((done) => setTimeout(done, 300)) })
    type(box, 'Ay')
    await waitForSearch()
    net.routes['GET /api/admin/access/people'] = OK([{ id: 'e2', fullName: 'Quliyeva Aynur', isOperator: false }])
    type(box, 'Aynur')
    await waitForSearch()
    await screen.findByText('Quliyeva Aynur')

    await act(async () => { forAy.release(OK([{ id: 'e3', fullName: 'Aydın Məmmədov', isOperator: false }])) })
    expect(screen.queryByText('Aydın Məmmədov')).toBeNull()
    expect(screen.getByText('Quliyeva Aynur')).toBeTruthy()
  })
})

it('the leave that stands in the way is dated the way the rest of the panel dates it', async () => {
  const onSubmit = async () => ({
    created: [],
    skipped: [{ employeeId: 'e1', fullName: 'Əliyev Elvin', reason: 'Overlaps', conflictType: 'Rest', conflictFrom: '2027-01-10', conflictTo: '2027-01-12' }],
  })
  render(<LeaveForm people={[{ id: 'e1', fullName: 'Əliyev Elvin' }]} onSubmit={onSubmit} />)
  await click(screen.getByLabelText(/Əliyev Elvin/))
  await click(screen.getByRole('button', { name: 'Əlavə et' }))
  expect(await screen.findByText(/10\.01\.2027 – 12\.01\.2027/)).toBeTruthy()
})
