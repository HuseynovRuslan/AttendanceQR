// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { EmployeesPage } from './EmployeesPage'

/**
 * The staff list when answers come late, or never come: whose records are on screen, what a form says when the
 * connection drops, and the PINs that are shown only once. The network is a fake answering by path; a route may also be
 * a promise (an answer the test lets go by hand) or 'drop' (the connection went — apiRequest throws, like the real one).
 */

type Answer = { status: number; data: unknown }
const net = vi.hoisted(() => ({
  role: 'Admin' as 'Admin' | 'Manager',
  routes: {} as Record<string, Answer | Promise<Answer> | 'drop'>,
  calls: [] as { method: string; path: string }[],
}))

vi.mock('../../auth/AuthContext', () => ({
  useAuth: () => ({
    token: 't', isAuthenticated: true, role: net.role, employeeId: 'me', email: 'sinaq@test.local',
    mustChangePin: false, saveToken: () => {}, logout: () => {}, profiles: [], switchProfile: () => {},
  }),
}))
vi.mock('../../api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../api/client')>()),
  apiRequest: vi.fn(async (path: string, opts?: { method?: string }) => {
    const method = opts?.method ?? 'GET'
    net.calls.push({ method, path })
    const answer = net.routes[`${method} ${path.split('?')[0]}`]
    if (answer === 'drop') throw new TypeError('Failed to fetch')
    return answer ?? { status: 404, data: { error: 'NotMocked' } }
  }),
}))

const OK = (data: unknown): Answer => ({ status: 200, data })

/** An answer the test releases itself, to put two answers in the wrong order. */
function heldAnswer() {
  let release!: (a: Answer) => void
  const promise = new Promise<Answer>((resolve) => { release = resolve })
  return { promise, release }
}

let scrolledTo: ReturnType<typeof vi.fn>
beforeEach(() => {
  scrolledTo = vi.fn()
  vi.stubGlobal('scrollTo', scrolledTo)
})
afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
  net.routes = {}
  net.calls = []
})

function person(id: string, fullName: string) {
  return {
    id, fullName, fatherName: null, position: 'Bağban', birthYear: null, phoneNumber: '501112233', role: 'Employee',
    locationId: 'b1', locationName: 'Park', managedLocationIds: [], managedLocationNames: [], isActive: true,
    activated: true, mustChangePin: false, lastActiveAtUtc: null, hasDevice: false, deviceLabel: null, boundAtUtc: null,
  }
}

function card(id: string, firstName: string, lastName: string) {
  return {
    ...person(id, `${firstName} ${lastName}`), firstName, lastName, email: null, birthDate: null, paperEmployer: null,
    paperSite: null, workStart: null, workEnd: null, monthlySalary: null, photoExempt: false, canFieldCheckIn: false,
    canShareDevice: false, qrlessCheckInOverride: null, requireGeofenceOverride: null, workCycleDays: null,
    workCycleOnDays: null, workCycleAnchor: null, scheduleId: null, createdAtUtc: '2026-01-01T00:00:00Z',
  }
}

const list = (people: unknown[], total = people.length) => OK({ items: people, total, page: 1, pageSize: 25 })

function adminRoutes() {
  net.role = 'Admin'
  net.routes = {
    'GET /api/admin/employees': list([person('a', 'Zaur Əliyev'), person('b', 'Aynur Həsənova')]),
    'GET /api/admin/employees/stats': OK({ total: 2, activated: 2, notStarted: 0, noPush: 0, noDevice: 0, leftCount: 0 }),
    'GET /api/admin/locations': OK([{ id: 'b1', name: 'Park' }]),
    'GET /api/admin/schedules': OK([]),
    'GET /api/tenant/group-companies': OK([]),
  }
}

function renderPage() {
  return render(
    <MemoryRouter initialEntries={['/admin/employees']}>
      <EmployeesPage />
    </MemoryRouter>,
  )
}

const click = (el: Element) => act(async () => { fireEvent.click(el) })

async function rowOf(name: string) {
  return (await screen.findByText(name)).closest('tr')!
}

async function chooseInMenu(name: string, item: string) {
  await click(within(await rowOf(name)).getByRole('button', { name: 'Digər əməliyyatlar' }))
  await click(screen.getAllByRole('menuitem').find((b) => b.textContent === item)!)
}

describe('«Davamiyyət» shows only the records of the person it names', () => {
  const day = (recordId: string, attendanceDate: string) => ({
    recordId, attendanceDate, locationId: 'b1', checkInAtUtc: `${attendanceDate}T04:00:00Z`,
    checkOutAtUtc: `${attendanceDate}T13:00:00Z`, status: 'OnTime',
  })
  const ZAUR_DAY = '2026-11-02'
  const AYNUR_DAY = '2026-11-17'

  it('takes the first person’s records off at once, while the second person’s are on their way', async () => {
    adminRoutes()
    const aynur = heldAnswer()
    net.routes['GET /api/attendance/employee/a'] = OK([day('r-a', ZAUR_DAY)])
    net.routes['GET /api/attendance/employee/b'] = aynur.promise
    renderPage()
    await chooseInMenu('Zaur Əliyev', 'Davamiyyət')
    expect(await screen.findByText(ZAUR_DAY)).toBeTruthy()

    await chooseInMenu('Aynur Həsənova', 'Davamiyyət')
    expect(screen.getByText('Aynur Həsənova — davamiyyət qeydləri')).toBeTruthy()
    expect(screen.queryByText(ZAUR_DAY)).toBeNull()

    await act(async () => { aynur.release(OK([day('r-b', AYNUR_DAY)])) })
    expect(await screen.findByText(AYNUR_DAY)).toBeTruthy()
  })

  it('drops the first person’s answer when it comes after the second person’s', async () => {
    adminRoutes()
    const zaur = heldAnswer()
    net.routes['GET /api/attendance/employee/a'] = zaur.promise
    net.routes['GET /api/attendance/employee/b'] = OK([day('r-b', AYNUR_DAY)])
    renderPage()
    await chooseInMenu('Zaur Əliyev', 'Davamiyyət')
    await chooseInMenu('Aynur Həsənova', 'Davamiyyət')
    expect(await screen.findByText(AYNUR_DAY)).toBeTruthy()

    await act(async () => { zaur.release(OK([day('r-a', ZAUR_DAY)])) })
    expect(screen.getByText(AYNUR_DAY)).toBeTruthy()
    expect(screen.queryByText(ZAUR_DAY)).toBeNull()
  })
})

describe('a dropped connection', () => {
  it('while saving: the form says so and can be used again', async () => {
    adminRoutes()
    net.routes['GET /api/admin/employees/a'] = OK(card('a', 'Zaur', 'Əliyev'))
    net.routes['PUT /api/admin/employees/a'] = 'drop'
    renderPage()
    await click(within(await rowOf('Zaur Əliyev')).getByText('Redaktə'))
    await click(await screen.findByRole('button', { name: /Yadda saxla/ }))

    expect(net.calls.some((c) => c.method === 'PUT')).toBe(true)
    expect(screen.queryByText('Yadda saxlanmadı')).toBeTruthy()
    expect((screen.getByRole('button', { name: /Yadda saxla/ }) as HTMLButtonElement).disabled).toBe(false)
    expect((screen.getByRole('button', { name: 'Ləğv et' }) as HTMLButtonElement).disabled).toBe(false)
  })

  it('after a save that went through: the person still reads as saved', async () => {
    adminRoutes()
    net.routes['GET /api/admin/employees/a'] = OK(card('a', 'Zaur', 'Əliyev'))
    net.routes['PUT /api/admin/employees/a'] = OK({ id: 'a' })
    renderPage()
    await click(within(await rowOf('Zaur Əliyev')).getByText('Redaktə'))
    const save = await screen.findByRole('button', { name: /Yadda saxla/ })
    net.routes['GET /api/admin/employees'] = 'drop'
    await click(save)

    expect(screen.queryByText('İşçi yeniləndi')).toBeTruthy()
    expect(screen.queryByText('Yadda saxlanmadı')).toBeNull()
  })

  it('after a manager added somebody: the temporary PIN is on screen all the same', async () => {
    net.role = 'Manager'
    net.routes = {
      'GET /api/manager/employees': OK([]),
      'GET /api/manager/employee-branches': OK([{ id: 'b1', name: 'Park', canCreate: true, canMove: true }]),
      'GET /api/manager/schedules': OK([]),
      'GET /api/manager/positions': OK([]),
      'GET /api/tenant/group-companies': OK([]),
      'POST /api/manager/employees': OK({ id: 'n1', tempPin: '4821' }),
    }
    renderPage()
    const add = await screen.findByRole('button', { name: /İşçi əlavə et/ })
    await waitFor(() => expect((add as HTMLButtonElement).disabled).toBe(false))
    await click(add)
    const form = document.querySelector('form')!
    const box = (label: string) => within(form).getByText(label).parentElement!.querySelector('input')!
    fireEvent.change(box('Ad'), { target: { value: 'Nigar' } })
    fireEvent.change(box('Soyad'), { target: { value: 'Quliyeva' } })
    fireEvent.change(box('Email (istəyə bağlı)'), { target: { value: 'nigar@test.local' } })
    net.routes['GET /api/manager/employees'] = 'drop'
    await act(async () => { fireEvent.submit(form) })

    expect(net.calls.some((c) => c.method === 'POST')).toBe(true)
    expect(screen.queryByText('4821')).toBeTruthy()
  })
})

describe('the PINs of a bulk import are shown once', () => {
  async function importOnePerson() {
    adminRoutes()
    net.routes['POST /api/admin/employees/bulk-import'] = OK({
      createdCount: 1, failedCount: 0, failed: [],
      created: [{ employeeId: 'n1', fullName: 'Nigar Quliyeva', phoneNumber: '501234567', tempPin: '7306' }],
    })
    renderPage()
    await rowOf('Zaur Əliyev')
    await click(screen.getByRole('button', { name: /İşçi əlavə et/ }))
    await click(screen.getByText('Toplu əlavə'))
    fireEvent.change(document.querySelector('textarea')!, { target: { value: 'Nigar Quliyeva, 0501234567' } })
    await click(screen.getByRole('button', { name: '1 işçini əlavə et' }))
    expect(await screen.findByText('7306')).toBeTruthy()
  }

  it.each([
    ['«Tək-tək»', async () => click(screen.getByText('Tək-tək'))],
    ['«İşçi əlavə et»', async () => click(screen.getByRole('button', { name: /İşçi əlavə et/ }))],
    ['a row’s «Redaktə»', async () => click(within(await rowOf('Zaur Əliyev')).getByText('Redaktə'))],
  ])('%s asks first, and «no» keeps them', async (_name, leave) => {
    await importOnePerson()
    net.routes['GET /api/admin/employees/a'] = OK(card('a', 'Zaur', 'Əliyev'))
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false)
    await leave()
    expect(screen.queryByText('7306')).toBeTruthy()
    expect(confirm).toHaveBeenCalledTimes(1)

    confirm.mockReturnValue(true)
    await leave()
    expect(screen.queryByText('7306')).toBeNull()
  })

  it('does not ask when nothing was imported', async () => {
    adminRoutes()
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false)
    renderPage()
    await rowOf('Zaur Əliyev')
    await click(screen.getByRole('button', { name: /İşçi əlavə et/ }))
    await click(screen.getByText('Toplu əlavə'))
    await click(screen.getByText('Tək-tək'))
    expect(screen.getByText('Yeni işçi')).toBeTruthy()
    expect(confirm).not.toHaveBeenCalled()
  })

  it('reads the list again after the import', async () => {
    const listReads = () => net.calls.filter((c) => c.path.startsWith('/api/admin/employees?')).length
    await importOnePerson()
    expect(listReads()).toBe(2)
  })
})

describe('a form opened from a row', () => {
  it('scrolls to the top, where the form is', async () => {
    adminRoutes()
    net.routes['GET /api/admin/employees/a'] = OK(card('a', 'Zaur', 'Əliyev'))
    renderPage()
    await click(within(await rowOf('Zaur Əliyev')).getByText('Redaktə'))
    await screen.findByText('İşçini redaktə et')
    expect(scrolledTo).toHaveBeenCalledWith({ top: 0, behavior: 'smooth' })
  })
})

describe('the last page emptied by a delete', () => {
  it('goes back to the page that exists instead of «Hələ işçi yoxdur»', async () => {
    adminRoutes()
    net.routes['GET /api/admin/employees'] = list([person('a', 'Zaur Əliyev')], 26)
    renderPage()
    await rowOf('Zaur Əliyev')
    await click(screen.getByRole('button', { name: 'Növbəti səhifə' }))
    expect(await screen.findByText('2 / 2')).toBeTruthy()

    // Twenty-five are left, so there is no second page any more: the server answers it with no rows.
    net.routes['DELETE /api/admin/employees/a'] = OK({ ok: true })
    net.routes['GET /api/admin/employees'] = list([], 25)
    vi.spyOn(window, 'confirm').mockReturnValue(true)
    await chooseInMenu('Zaur Əliyev', 'Sil')

    const lastListRead = () => {
      const reads = net.calls.filter((c) => c.path.startsWith('/api/admin/employees?'))
      return reads[reads.length - 1].path
    }
    await waitFor(() => expect(lastListRead()).toContain('page=1&'))
    expect(screen.queryByText('2 / 2')).toBeNull()
  })
})
