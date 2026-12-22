// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { EmployeesPage } from './EmployeesPage'
import { AdminRoute } from '../../components/AdminRoute'

/**
 * The one staff list (Phase 4), rendered in a browser-like DOM for an admin and for a branch manager. The
 * network is a fake answering by path — the shapes are the server's; what each role is sent is the
 * server's own rule (a manager's roster has no salary, no role, and a per-row «may I change this»).
 */

type Answer = { status: number; data: unknown }
const net = vi.hoisted(() => ({
  role: 'Admin' as 'Admin' | 'Manager' | 'Employee',
  routes: {} as Record<string, Answer>,
  calls: [] as { method: string; path: string; body: unknown }[],
}))

vi.mock('../../auth/AuthContext', () => ({
  useAuth: () => ({
    token: 't', isAuthenticated: true, role: net.role, employeeId: 'me', email: 'sinaq@test.local',
    mustChangePin: false, saveToken: () => {}, logout: () => {}, profiles: [], switchProfile: () => {},
  }),
}))
vi.mock('../../api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../api/client')>()),
  apiRequest: vi.fn(async (path: string, opts?: { method?: string; body?: unknown }) => {
    const method = opts?.method ?? 'GET'
    net.calls.push({ method, path, body: opts?.body })
    const key = `${method} ${path.split('?')[0]}`
    return net.routes[key] ?? { status: 404, data: { error: 'NotMocked' } }
  }),
}))

afterEach(() => {
  cleanup()
  net.routes = {}
  net.calls = []
})

const OK = (data: unknown): Answer => ({ status: 200, data })

function adminRow(id: string, fullName: string) {
  return {
    id, fullName, fatherName: null, position: 'Bağban', birthYear: null, phoneNumber: '501112233', role: 'Employee',
    locationId: 'b1', locationName: 'Park', managedLocationIds: [], managedLocationNames: [], isActive: true,
    activated: true, mustChangePin: false, lastActiveAtUtc: null, hasDevice: false, deviceLabel: null, boundAtUtc: null,
  }
}

function managerRow(id: string, fullName: string, over: Record<string, unknown> = {}) {
  return {
    id, fullName, firstName: null, lastName: null, fatherName: null, position: 'Bağban', phoneNumber: '501112233',
    email: null, locationId: 'b1', locationName: 'Park', birthDate: null, birthYear: null, workStart: null, workEnd: null,
    scheduleId: null, workCycleDays: null, workCycleOnDays: null, workCycleAnchor: null, photoExempt: false,
    canFieldCheckIn: false, canShareDevice: false, isActive: true, activated: true, manageable: true, isColleague: false,
    qrlessCheckInOverride: null, requireGeofenceOverride: null,
    ...over,
  }
}

function adminRoutes(list: Answer) {
  net.role = 'Admin'
  net.routes = {
    'GET /api/admin/employees': list,
    'GET /api/admin/employees/stats': OK({ total: 1, activated: 1, notStarted: 0, noPush: 0, noDevice: 0, leftCount: 0 }),
    'GET /api/admin/locations': OK([{ id: 'b1', name: 'Park' }]),
    'GET /api/admin/schedules': OK([]),
    'GET /api/tenant/group-companies': OK([]),
  }
}

function managerRoutes(roster: Answer) {
  net.role = 'Manager'
  net.routes = {
    'GET /api/manager/employees': roster,
    'GET /api/manager/employee-branches': OK([{ id: 'b1', name: 'Park', canCreate: true, canMove: true }]),
    'GET /api/manager/schedules': OK([]),
    'GET /api/manager/positions': OK([{ name: 'Bağban' }]),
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

/** The text of the list's own empty/failed row, once the first answer is in. */
async function emptyRowText() {
  await waitFor(() => expect(screen.queryByText('Yüklənir…')).toBeNull())
  const cell = document.querySelector('tbody td[colspan]')
  return cell?.textContent?.trim() ?? ''
}

describe('a refused list is not an empty list', () => {
  it('admin: 403 reads «icazəniz yoxdur», never «Hələ işçi yoxdur»', async () => {
    adminRoutes({ status: 403, data: { error: 'Forbidden' } })
    renderPage()
    const text = await emptyRowText()
    expect(text).toContain('icazəniz yoxdur')
    expect(text).not.toContain('Hələ işçi yoxdur')
  })

  it('admin: a server failure reads «yüklənmədi»', async () => {
    adminRoutes({ status: 500, data: null })
    renderPage()
    expect(await emptyRowText()).toContain('yüklənmədi')
  })

  it('admin: a real empty company still says so', async () => {
    adminRoutes(OK({ items: [], total: 0, page: 1, pageSize: 25 }))
    renderPage()
    expect(await emptyRowText()).toContain('Hələ işçi yoxdur')
  })

  it('manager: their own roster refused reads «icazəniz yoxdur»', async () => {
    managerRoutes({ status: 403, data: { error: 'Forbidden' } })
    renderPage()
    const text = await emptyRowText()
    expect(text).toContain('icazəniz yoxdur')
    expect(text).not.toContain('Hələ işçi yoxdur')
  })
})

describe('the admin’s bulk grants (2026-11-11)', () => {
  it('«Ortaq telefon» goes to its own admin route with no capability in the body', async () => {
    adminRoutes(OK({ items: [adminRow('e1', 'Zaur Əliyev')], total: 1, page: 1, pageSize: 25 }))
    net.routes['POST /api/admin/employees/bulk-permission/share-device'] = OK({ changed: 1, total: 1, skipped: 0, allowed: true })
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(true)
    try {
      renderPage()

      const row = (await screen.findByText('Zaur Əliyev')).closest('tr')!
      await act(async () => {
        fireEvent.click(within(row).getByRole('checkbox'))
      })
      await act(async () => {
        fireEvent.click(screen.getByText('Ortaq telefon'))
      })
      expect(await screen.findByText('1 nəfərə ortaq telefon icazəsi verildi')).toBeTruthy()
      const call = net.calls.find((c) => c.method === 'POST')!
      expect(call.path).toBe('/api/admin/employees/bulk-permission/share-device')
      expect(call.body).toEqual({ employeeIds: ['e1'], allowed: true })
    } finally {
      confirm.mockRestore()
    }
  })
})

describe('moving somebody to another branch takes their old branch’s shift off (2026-12-22)', () => {
  // A shift pinned to «Park», one pinned to «Zoo», and one the whole company shares.
  const shift = (id: string, name: string, locationId: string | null) => ({
    id, name, locationId, locationName: null, shiftStart: '08:00', shiftEnd: '18:00', isOvernight: false, isFlexible: false,
  })
  const SHIFTS = [shift('s-park', 'Park növbəsi', 'b1'), shift('s-zoo', 'Zoo növbəsi', 'b2'), shift('s-all', 'Gündüz-1', null)]
  const NONE = '— növbə yoxdur (filialın saatları) —'

  function adminCard(scheduleId: string | null) {
    return {
      ...adminRow('e1', 'Günel Əhmədova'), firstName: 'Günel', lastName: 'Əhmədova', email: null, birthDate: null,
      paperEmployer: null, paperSite: null, workStart: null, workEnd: null, monthlySalary: null, photoExempt: false,
      canFieldCheckIn: false, canShareDevice: false, qrlessCheckInOverride: null, requireGeofenceOverride: null,
      workCycleDays: null, workCycleOnDays: null, workCycleAnchor: null, scheduleId, createdAtUtc: '2026-01-01T00:00:00Z',
    }
  }

  function adminMoving(scheduleId: string | null) {
    adminRoutes(OK({ items: [adminRow('e1', 'Günel Əhmədova')], total: 1, page: 1, pageSize: 25 }))
    net.routes['GET /api/admin/locations'] = OK([{ id: 'b1', name: 'Park' }, { id: 'b2', name: 'Zoo' }])
    net.routes['GET /api/admin/schedules'] = OK(SHIFTS)
    net.routes['GET /api/admin/employees/e1'] = OK(adminCard(scheduleId))
  }

  /** The form's picker that offers this option. */
  function formSelect(option: string): HTMLSelectElement {
    const found = [...document.querySelectorAll('form select')].find((el) =>
      [...(el as HTMLSelectElement).options].some((o) => o.textContent === option))
    if (!found) throw new Error(`no picker offers «${option}»`)
    return found as HTMLSelectElement
  }
  const shown = (sel: HTMLSelectElement) => sel.options[sel.selectedIndex]?.textContent ?? ''
  const offered = (sel: HTMLSelectElement) => [...sel.options].map((o) => o.textContent ?? '')

  async function openEdit(name: string) {
    const row = (await screen.findByText(name)).closest('tr')!
    await act(async () => {
      fireEvent.click(within(row).getByText('Redaktə'))
    })
    await screen.findByRole('button', { name: /Yadda saxla/ })
  }

  async function moveTo(branch: string) {
    const branches = formSelect('Zoo')
    const id = [...branches.options].find((o) => o.textContent === branch)!.value
    await act(async () => {
      fireEvent.change(branches, { target: { value: id } })
    })
  }

  it('admin: the pinned shift comes off, the picker says so, and the save sends no shift', async () => {
    adminMoving('s-park')
    net.routes['PUT /api/admin/employees/e1'] = OK({ id: 'e1' })
    renderPage()
    await openEdit('Günel Əhmədova')
    expect(shown(formSelect(NONE))).toContain('Park növbəsi')

    await moveTo('Zoo')

    const shifts = formSelect(NONE)
    expect(shifts.value).toBe('')
    expect(shown(shifts)).toBe(NONE)
    expect(offered(shifts).some((t) => t.includes('Park növbəsi'))).toBe(false)
    expect(offered(shifts).some((t) => t.includes('Zoo növbəsi'))).toBe(true)
    expect(screen.getByText(/«Park növbəsi» əvvəlki filialın növbəsidir/)).toBeTruthy()

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Yadda saxla/ }))
    })
    await waitFor(() => expect(net.calls.some((c) => c.method === 'PUT')).toBe(true))
    const body = net.calls.find((c) => c.method === 'PUT')!.body as Record<string, unknown>
    expect(body.locationId).toBe('b2')
    expect(body.scheduleId).toBeNull()
  })

  it('admin: going back puts the shift back; a company-wide shift never comes off', async () => {
    adminMoving('s-park')
    renderPage()
    await openEdit('Günel Əhmədova')
    await moveTo('Zoo')
    await moveTo('Park')
    expect(formSelect(NONE).value).toBe('s-park')
    expect(screen.queryByText(/əvvəlki filialın növbəsidir/)).toBeNull()
    cleanup()

    adminMoving('s-all')
    renderPage()
    await openEdit('Günel Əhmədova')
    await moveTo('Zoo')
    expect(formSelect(NONE).value).toBe('s-all')
    expect(screen.queryByText(/əvvəlki filialın növbəsidir/)).toBeNull()
  })

  it('admin: a shift the branch does not offer is shown, not read as «növbə yoxdur»', async () => {
    // Already wrong on the card (written before the rule): the picker must say what a save will send.
    adminMoving('s-zoo')
    renderPage()
    await openEdit('Günel Əhmədova')
    const shifts = formSelect(NONE)
    expect(shifts.value).toBe('s-zoo')
    expect(shown(shifts)).toBe('Zoo növbəsi — başqa filialın növbəsi')
  })

  it('admin: a refusal for another branch’s shift says so, not «Yadda saxlanmadı»', async () => {
    adminMoving('s-all')
    net.routes['PUT /api/admin/employees/e1'] = { status: 400, data: { error: 'ScheduleBelongsToOtherBranch' } }
    renderPage()
    await openEdit('Günel Əhmədova')
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Yadda saxla/ }))
    })
    expect(await screen.findByText('Seçilmiş növbə başqa filiala aiddir. Bu filial üçün növbə seçin.')).toBeTruthy()
  })

  it('manager: the shift list follows the branch, and a move takes the pinned shift off', async () => {
    // Their list has said which branch a shift is pinned to since 2026-09-12; the form used to drop it and
    // offer every shift in the company on every card, the old branch's included.
    managerRoutes(OK([managerRow('m1', 'Günel Əhmədova', { scheduleId: 's-park' })]))
    net.routes['GET /api/manager/employee-branches'] = OK([
      { id: 'b1', name: 'Park', canCreate: true, canMove: true },
      { id: 'b2', name: 'Zoo', canCreate: true, canMove: true },
    ])
    net.routes['GET /api/manager/schedules'] = OK(SHIFTS)
    net.routes['GET /api/manager/employees/m1'] = OK(managerRow('m1', 'Günel Əhmədova', { scheduleId: 's-park' }))
    net.routes['PUT /api/manager/employees/m1'] = OK({ id: 'm1' })
    renderPage()
    await openEdit('Günel Əhmədova')
    expect(offered(formSelect(NONE)).some((t) => t.includes('Zoo növbəsi'))).toBe(false)

    await moveTo('Zoo')

    const shifts = formSelect(NONE)
    expect(shifts.value).toBe('')
    expect(offered(shifts).some((t) => t.includes('Park növbəsi'))).toBe(false)
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Yadda saxla/ }))
    })
    await waitFor(() => expect(net.calls.some((c) => c.method === 'PUT')).toBe(true))
    const body = net.calls.find((c) => c.method === 'PUT')!.body as Record<string, unknown>
    expect(body.locationId).toBe('b2')
    expect(body.scheduleId).toBeNull()
  })
})

describe('the admin screen is the admin screen it was', () => {
  it('reads the admin roster and keeps the company tools', async () => {
    adminRoutes(OK({ items: [adminRow('e1', 'Zaur Əliyev')], total: 1, page: 1, pageSize: 25 }))
    renderPage()
    expect(await screen.findByText('Zaur Əliyev')).toBeTruthy()
    expect(screen.getByText('Referansları sıfırla')).toBeTruthy()
    expect(screen.getByLabelText('Status')).toBeTruthy()
    expect(screen.getByLabelText('Rol')).toBeTruthy()
    expect(net.calls.some((c) => c.path.startsWith('/api/manager/'))).toBe(false)
  })
})

describe('a branch manager on the same screen', () => {
  const ROSTER = [
    managerRow('a', 'Aynur Həsənova', { qrlessCheckInOverride: null }),
    managerRow('m', 'Murad Menecer', { isColleague: true, manageable: true }),
    managerRow('x', 'Xanım Admin', { isColleague: true, manageable: false, phoneNumber: null }),
  ]

  it('reads only their own endpoints and shows no company tool', async () => {
    managerRoutes(OK(ROSTER))
    renderPage()
    expect(await screen.findByText('Aynur Həsənova')).toBeTruthy()
    expect(screen.queryByText('Referansları sıfırla')).toBeNull()
    expect(screen.queryByLabelText('Status')).toBeNull()
    expect(screen.queryByLabelText('Rol')).toBeNull()
    expect(net.calls.filter((c) => c.path.startsWith('/api/admin/'))).toEqual([])
  })

  it('hides the buttons the server would refuse: a row they may not change is view-only', async () => {
    managerRoutes(OK(ROSTER))
    renderPage()
    const adminCell = (await screen.findByText('Xanım Admin')).closest('tr')!
    expect(within(adminCell).getByText('yalnız baxış')).toBeTruthy()
    expect(within(adminCell).queryByText('Redaktə')).toBeNull()
    expect((within(adminCell).getByRole('checkbox') as HTMLInputElement).disabled).toBe(true)

    const own = screen.getByText('Aynur Həsənova').closest('tr')!
    expect(within(own).getByText('Redaktə')).toBeTruthy()
    // A colleague is editable one at a time, but never ticked for a bulk action.
    const colleague = screen.getByText('Murad Menecer').closest('tr')!
    expect(within(colleague).getByText('Redaktə')).toBeTruthy()
    expect((within(colleague).getByRole('checkbox') as HTMLInputElement).disabled).toBe(true)
  })

  it('a save sends the person’s QR-less and GPS overrides back from their own card — and no salary or role', async () => {
    managerRoutes(OK(ROSTER))
    net.routes['GET /api/manager/employees/a'] = OK({
      ...managerRow('a', 'Aynur Həsənova'),
      firstName: 'Aynur', lastName: 'Həsənova', email: 'aynur@test.local',
      qrlessCheckInOverride: true, requireGeofenceOverride: false, canShareDevice: true, photoExempt: true,
    })
    net.routes['PUT /api/manager/employees/a'] = OK({ id: 'a' })
    renderPage()

    const own = (await screen.findByText('Aynur Həsənova')).closest('tr')!
    await act(async () => {
      fireEvent.click(within(own).getByText('Redaktə'))
    })
    const save = await screen.findByRole('button', { name: /Yadda saxla/ })
    // The form says what is stored: QR-less on, and the GPS wall NOT required (false) — «yalnız ölç».
    const shown = [...document.querySelectorAll('form select')].map((el) => {
      const sel = el as HTMLSelectElement
      return sel.options[sel.selectedIndex]?.textContent ?? ''
    })
    expect(shown).toContain('QR-suz — üz və GPS ilə giriş etsin')
    expect(shown.some((t) => t.startsWith('Rədd etmə — yalnız ölç'))).toBe(true)
    await act(async () => {
      fireEvent.click(save)
    })

    await waitFor(() => expect(net.calls.some((c) => c.method === 'PUT')).toBe(true))
    const put = net.calls.find((c) => c.method === 'PUT')!
    expect(put.path).toBe('/api/manager/employees/a')
    const body = put.body as Record<string, unknown>
    expect(body.qrlessCheckInOverride).toBe(true)
    expect(body.requireGeofenceOverride).toBe(false)
    expect(body.photoExempt).toBe(true)
    expect(body.email).toBe('aynur@test.local')
    for (const never of ['monthlySalary', 'role', 'managedLocationIds', 'canShareDevice'])
      expect(never in body).toBe(false)
  })
})

/** The row's «⋯» menu, opened: the labels it offers. */
async function rowMenu(name: string): Promise<HTMLElement[]> {
  const row = (await screen.findByText(name)).closest('tr')!
  const dots = within(row).queryByRole('button', { name: 'Digər əməliyyatlar' })
  if (!dots) return []
  await act(async () => {
    fireEvent.click(dots)
  })
  return screen.queryAllByRole('menuitem')
}

describe('a branch manager lets somebody go from the row (2026-11-04)', () => {
  // A Legacy operator over 24 branches reported they could not deactivate anybody. The right was there: the
  // form's «Status» dropdown worked. But the roster never said who could be switched off, so the row's menu —
  // where an admin finds «Sil» — offered only «PIN sıfırla».
  const ROSTER = [
    managerRow('a', 'Aynur Həsənova', { deactivatable: true }),
    managerRow('m', 'Murad Menecer', { isColleague: true, manageable: true, deactivatable: false }),
    managerRow('t', 'Tural Tabelsiz', { deactivatable: false }),
  ]

  it('offers «Deaktiv et» only where the server said so — never «Sil»', async () => {
    managerRoutes(OK(ROSTER))
    renderPage()
    const own = await rowMenu('Aynur Həsənova')
    expect(own.map((b) => b.textContent)).toContain('Deaktiv et')
    expect(own.some((b) => b.textContent === 'Sil')).toBe(false)
    cleanup()

    managerRoutes(OK(ROSTER))
    renderPage()
    expect((await rowMenu('Murad Menecer')).some((b) => b.textContent === 'Deaktiv et')).toBe(false)
    cleanup()

    managerRoutes(OK(ROSTER))
    renderPage()
    expect((await rowMenu('Tural Tabelsiz')).some((b) => b.textContent === 'Deaktiv et')).toBe(false)
  })

  it('switches the person off with their whole card re-sent, so nothing about them is cleared', async () => {
    managerRoutes(OK(ROSTER))
    net.routes['GET /api/manager/employees/a'] = OK({
      ...managerRow('a', 'Aynur Həsənova', { deactivatable: true }),
      email: 'aynur@test.local', scheduleId: 's1', paperSite: 'Park sənəddə',
      qrlessCheckInOverride: true, requireGeofenceOverride: false, photoExempt: true,
    })
    net.routes['PUT /api/manager/employees/a'] = OK({ id: 'a' })
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(true)
    renderPage()

    const item = (await rowMenu('Aynur Həsənova')).find((b) => b.textContent === 'Deaktiv et')!
    await act(async () => {
      fireEvent.click(item)
    })
    await waitFor(() => expect(net.calls.some((c) => c.method === 'PUT')).toBe(true))
    expect(confirm.mock.calls[0][0]).toContain('tarixçəsi qalır')
    const put = net.calls.find((c) => c.method === 'PUT')!
    expect(put.path).toBe('/api/manager/employees/a')
    const body = put.body as Record<string, unknown>
    expect(body.isActive).toBe(false)
    expect(body.scheduleId).toBe('s1')
    expect(body.paperSite).toBe('Park sənəddə')
    expect(body.qrlessCheckInOverride).toBe(true)
    expect(body.requireGeofenceOverride).toBe(false)
    expect(body.photoExempt).toBe(true)
    expect(body.email).toBe('aynur@test.local')
    for (const never of ['monthlySalary', 'role', 'managedLocationIds'])
      expect(never in body).toBe(false)
    // Never the delete endpoint.
    expect(net.calls.some((c) => c.method === 'DELETE')).toBe(false)
    expect(await screen.findByText(/deaktiv edildi/)).toBeTruthy()
    confirm.mockRestore()
  })

  it('a refused check-in exception says so in Azerbaijani, and a legacy manager’s controls stay open', async () => {
    managerRoutes(OK(ROSTER))
    net.routes['GET /api/manager/employees/a'] = OK({ ...managerRow('a', 'Aynur Həsənova'), email: 'aynur@test.local' })
    net.routes['PUT /api/manager/employees/a'] = { status: 403, data: { error: 'CheckInRulesNotAllowed' } }
    renderPage()

    const row = (await screen.findByText('Aynur Həsənova')).closest('tr')!
    await act(async () => {
      fireEvent.click(within(row).getByText('Redaktə'))
    })
    const save = await screen.findByRole('button', { name: /Yadda saxla/ })
    // Legacy: today's manager holds both rights over their branches — nothing is locked.
    const field = screen.getByText('Sahə girişi icazəsi').closest('label')!.querySelector('input') as HTMLInputElement
    expect(field.disabled).toBe(false)
    expect(screen.queryByText(/Bu ayarı dəyişmək hüququnuz yoxdur/)).toBeNull()

    await act(async () => {
      fireEvent.click(save)
    })
    expect(await screen.findByText(/Fərdi giriş rejimini \(QR posteri, GPS divarı, giriş şəkli\) dəyişmək hüququnuz yoxdur/))
      .toBeTruthy()
  })

  it('a refusal says which rule refused it', async () => {
    managerRoutes(OK(ROSTER))
    net.routes['GET /api/manager/employees/a'] = OK(managerRow('a', 'Aynur Həsənova', { deactivatable: true }))
    net.routes['PUT /api/manager/employees/a'] = { status: 403, data: { error: 'DeactivateNotAllowed' } }
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(true)
    renderPage()

    const item = (await rowMenu('Aynur Həsənova')).find((b) => b.textContent === 'Deaktiv et')!
    await act(async () => {
      fireEvent.click(item)
    })
    expect(await screen.findByText('Bu filialda işçini işdən çıxartmaq hüququnuz yoxdur')).toBeTruthy()
    confirm.mockRestore()
  })
})

describe('a company switched to Enforced: the list follows the role in the model', () => {
  const TIMEKEEPER = ['dashboard.view', 'attendance.view', 'employees.view', 'employees.contacts.view', 'employees.create',
    'employees.update', 'employees.reset_pin', 'devices.view', 'devices.approve', 'schedules.view', 'schedules.manage',
    'schedules.assign', 'leaves.view', 'leaves.manage', 'field_visits.view', 'notifications.staff_alerts']
  const OBSERVER = ['dashboard.view', 'attendance.view', 'employees.view', 'leaves.view', 'schedules.view',
    'locations.view', 'field_visits.view']

  /** Behind the real door: plain staff by token waits for /api/me/access, as in the app. */
  function renderEnforced(tokenRole: 'Admin' | 'Manager' | 'Employee', perms: string[], companyAdmin = false) {
    net.role = tokenRole
    net.routes['GET /api/me/access'] = OK({
      mode: 'Enforced', legacyRole: tokenRole, panel: true, companyAdmin,
      permissions: perms.map((key) => ({ key, label: key, company: companyAdmin, locationIds: companyAdmin ? [] : ['b1'] })),
      assignments: [], branches: [{ id: 'b1', name: 'Park', structureId: null }],
    })
    return render(
      <MemoryRouter initialEntries={['/admin/employees']}>
        <AdminRoute><EmployeesPage /></AdminRoute>
      </MemoryRouter>,
    )
  }

  it('an observer reads their branch through the narrowed endpoints and gets nothing to press', async () => {
    managerRoutes(OK([managerRow('a', 'Aynur Həsənova', { manageable: false, phoneNumber: null })]))
    renderEnforced('Employee', OBSERVER)
    const row = (await screen.findByText('Aynur Həsənova')).closest('tr')!
    expect(within(row).getByText('yalnız baxış')).toBeTruthy()
    expect(screen.queryByText('İşçi əlavə et')).toBeNull()
    expect(screen.queryByText('PIN sıfırla · nömrəni dəyiş')).toBeNull()
    expect(net.calls.filter((c) => c.path.startsWith('/api/admin/'))).toEqual([])
  })

  it('a timekeeper adds and edits their own people — the manager’s desk, not the admin’s', async () => {
    managerRoutes(OK([managerRow('a', 'Aynur Həsənova')]))
    net.routes['GET /api/manager/credential-targets'] = OK([])
    renderEnforced('Employee', TIMEKEEPER)
    const row = (await screen.findByText('Aynur Həsənova')).closest('tr')!
    expect(within(row).getByText('Redaktə')).toBeTruthy()
    expect(screen.getByText('İşçi əlavə et')).toBeTruthy()
    expect(screen.getByText('PIN sıfırla · nömrəni dəyiş')).toBeTruthy()
    expect(net.calls.filter((c) => c.path.startsWith('/api/admin/'))).toEqual([])
  })

  // E2E, 2026-10-17: the form read its branches from /locations («locations.view»), which a Tabelçi does not
  // hold — the 403 left the list empty and «İşçi əlavə et» disabled for every Tabelçi.
  it('a timekeeper’s «İşçi əlavə et» works without «locations.view», offering only where they may add', async () => {
    managerRoutes(OK([managerRow('a', 'Aynur Həsənova')]))
    net.routes['GET /api/manager/credential-targets'] = OK([])
    net.routes['GET /api/manager/locations'] = { status: 403, data: null }
    net.routes['GET /api/manager/employee-branches'] = OK([
      { id: 'b1', name: 'Park', canCreate: true, canMove: true },
      { id: 'b2', name: 'Bağ', canCreate: false, canMove: false },
    ])
    renderEnforced('Employee', TIMEKEEPER)
    await screen.findByText('Aynur Həsənova')
    const add = screen.getByRole('button', { name: /İşçi əlavə et/ }) as HTMLButtonElement
    await waitFor(() => expect(add.disabled).toBe(false))
    await act(async () => {
      fireEvent.click(add)
    })
    const branch = [...document.querySelectorAll('form select')].find((el) =>
      el.previousElementSibling?.textContent === 'Filial') as HTMLSelectElement
    expect([...branch.options].map((o) => o.textContent)).toEqual(['Park'])
    expect(net.calls.some((c) => c.path === '/api/manager/locations')).toBe(false)
  })

  it('a timekeeper cannot switch a person off: the card says so and the status is locked', async () => {
    managerRoutes(OK([managerRow('a', 'Aynur Həsənova')]))
    net.routes['GET /api/manager/credential-targets'] = OK([])
    net.routes['GET /api/manager/employees/a'] = OK({ ...managerRow('a', 'Aynur Həsənova'), deactivatable: false })
    renderEnforced('Employee', TIMEKEEPER)
    const row = (await screen.findByText('Aynur Həsənova')).closest('tr')!
    await act(async () => {
      fireEvent.click(within(row).getByText('Redaktə'))
    })
    await screen.findByRole('button', { name: /Yadda saxla/ })
    const status = [...document.querySelectorAll('form select')].find((el) =>
      el.previousElementSibling?.textContent === 'Status') as HTMLSelectElement
    expect(status.disabled).toBe(true)
    expect(screen.getByText('İşdən çıxartmaq hüququnuz yoxdur')).toBeTruthy()
  })

  // 2026-11-11: a person's check-in exceptions — field check-in, their own QR / GPS-wall settings, the photo —
  // are «field_checkin.grant» and «checkin_rules.override», not part of «employees.update». The server refuses a
  // change without them; the form shows what is set, locks it, and sends it back as it is.
  const EXCEPTIONS_SET = {
    canFieldCheckIn: true, qrlessCheckInOverride: true, requireGeofenceOverride: false, photoExempt: true,
  }

  /** The four controls, as the open form shows them. */
  function exceptionControls() {
    const box = (label: string) => screen.getByText(label).closest('label')!.querySelector('input') as HTMLInputElement
    const select = (label: string) => [...document.querySelectorAll('form select')].find((el) =>
      el.closest('label')?.textContent?.trimStart().startsWith(label)) as HTMLSelectElement
    return {
      field: box('Sahə girişi icazəsi'),
      photo: box('Giriş şəkli tələb olunmasın'),
      qr: select('QR posteri'),
      fence: select('GPS divarı'),
    }
  }

  async function openEdit(name: string) {
    const row = (await screen.findByText(name)).closest('tr')!
    await act(async () => {
      fireEvent.click(within(row).getByText('Redaktə'))
    })
    return screen.findByRole('button', { name: /Yadda saxla/ })
  }

  it('a timekeeper sees a person’s check-in exceptions locked, and a save sends them back unchanged', async () => {
    managerRoutes(OK([managerRow('a', 'Aynur Həsənova')]))
    net.routes['GET /api/manager/credential-targets'] = OK([])
    net.routes['GET /api/manager/employees/a'] = OK({
      ...managerRow('a', 'Aynur Həsənova', EXCEPTIONS_SET), email: 'aynur@test.local', deactivatable: false,
    })
    net.routes['PUT /api/manager/employees/a'] = OK({ id: 'a' })
    renderEnforced('Employee', TIMEKEEPER)

    const save = await openEdit('Aynur Həsənova')
    const c = exceptionControls()
    expect([c.field.disabled, c.photo.disabled, c.qr.disabled, c.fence.disabled]).toEqual([true, true, true, true])
    // What is set is shown, not blanked.
    expect(c.field.checked).toBe(true)
    expect(c.photo.checked).toBe(true)
    expect(c.qr.value).toBe('on')
    expect(c.fence.value).toBe('off')
    expect(screen.getAllByText('Bu ayarı dəyişmək hüququnuz yoxdur — hazırkı vəziyyət saxlanılır.')).toHaveLength(3)

    await act(async () => {
      fireEvent.click(save)
    })
    await waitFor(() => expect(net.calls.some((c) => c.method === 'PUT')).toBe(true))
    const body = net.calls.find((c) => c.method === 'PUT')!.body as Record<string, unknown>
    expect(body.canFieldCheckIn).toBe(true)
    expect(body.qrlessCheckInOverride).toBe(true)
    expect(body.requireGeofenceOverride).toBe(false)
    expect(body.photoExempt).toBe(true)
  })

  it('a timekeeper’s bulk bar offers no «Sahə ziyarəti»; an operator holding the right gets it', async () => {
    managerRoutes(OK([managerRow('a', 'Aynur Həsənova')]))
    net.routes['GET /api/manager/credential-targets'] = OK([])
    renderEnforced('Employee', TIMEKEEPER)
    const row = (await screen.findByText('Aynur Həsənova')).closest('tr')!
    await act(async () => {
      fireEvent.click(within(row).getByRole('checkbox'))
    })
    expect(await screen.findByText(/işçi seçildi/)).toBeTruthy()
    expect(screen.queryByText('Sahə ziyarəti')).toBeNull()
    cleanup()

    managerRoutes(OK([managerRow('a', 'Aynur Həsənova')]))
    net.routes['GET /api/manager/credential-targets'] = OK([])
    renderEnforced('Employee', [...TIMEKEEPER, 'field_checkin.grant'])
    const row2 = (await screen.findByText('Aynur Həsənova')).closest('tr')!
    await act(async () => {
      fireEvent.click(within(row2).getByRole('checkbox'))
    })
    expect(await screen.findByText('Sahə ziyarəti')).toBeTruthy()
  })

  // 2026-11-11: the two bulk grants are two rights — «Ortaq telefon» devices.share_grant, «Sahə ziyarəti»
  // field_checkin.grant — each on its own route. Giving and taking back are offered only to the right's holder.
  async function bulkOffers(perms: string[]) {
    managerRoutes(OK([managerRow('a', 'Aynur Həsənova')]))
    net.routes['GET /api/manager/credential-targets'] = OK([])
    renderEnforced('Employee', perms)
    const row = (await screen.findByText('Aynur Həsənova')).closest('tr')!
    await act(async () => {
      fireEvent.click(within(row).getByRole('checkbox'))
    })
    await screen.findByText(/işçi seçildi/)
    const bar = {
      share: screen.queryByText('Ortaq telefon') !== null,
      field: screen.queryByText('Sahə ziyarəti') !== null,
    }
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: /Daha çox/ }))
    })
    const back = {
      share: screen.queryByText('Ortaq telefon icazəsini geri al') !== null,
      field: screen.queryByText('Sahə ziyarəti icazəsini geri al') !== null,
    }
    cleanup()
    return { bar, back }
  }

  it('each bulk grant — giving and taking back — is offered only to the holder of its own right', async () => {
    const cases: [string[], boolean, boolean][] = [
      [['devices.share_grant'], true, false],
      [['field_checkin.grant'], false, true],
      [[], false, false],
      [['devices.share_grant', 'field_checkin.grant'], true, true],
    ]
    for (const [extra, share, field] of cases) {
      const seen = await bulkOffers([...TIMEKEEPER, ...extra])
      expect({ rights: extra, ...seen }).toEqual({
        rights: extra, bar: { share, field }, back: { share, field },
      })
    }
  })

  it('a bulk grant goes to its own route and says how many changed and who was skipped', async () => {
    managerRoutes(OK([managerRow('a', 'Aynur Həsənova'), managerRow('b', 'Bəhruz Quliyev')]))
    net.routes['GET /api/manager/credential-targets'] = OK([])
    net.routes['POST /api/manager/employees/bulk-permission/share-device'] = OK({ changed: 1, total: 1, skipped: 1, allowed: true })
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(true)
    try {
      renderEnforced('Employee', [...TIMEKEEPER, 'devices.share_grant'])

      for (const name of ['Aynur Həsənova', 'Bəhruz Quliyev']) {
        const row = (await screen.findByText(name)).closest('tr')!
        await act(async () => {
          fireEvent.click(within(row).getByRole('checkbox'))
        })
      }
      await act(async () => {
        fireEvent.click(screen.getByText('Ortaq telefon'))
      })
      expect(await screen.findByText(
        '1 nəfərə ortaq telefon icazəsi verildi · 1 nəfər buraxıldı — onlar üçün bu icazəni dəyişmək hüququnuz yoxdur',
      )).toBeTruthy()
      const call = net.calls.find((c) => c.method === 'POST')!
      expect(call.path).toBe('/api/manager/employees/bulk-permission/share-device')
      expect(call.body).toEqual({ employeeIds: ['a', 'b'], allowed: true })
    } finally {
      confirm.mockRestore()
    }
  })

  it('a refused bulk grant names the right that is missing', async () => {
    managerRoutes(OK([managerRow('a', 'Aynur Həsənova')]))
    net.routes['GET /api/manager/credential-targets'] = OK([])
    net.routes['POST /api/manager/employees/bulk-permission/field-check-in'] = { status: 403, data: null }
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(true)
    try {
      renderEnforced('Employee', [...TIMEKEEPER, 'field_checkin.grant'])

      const row = (await screen.findByText('Aynur Həsənova')).closest('tr')!
      await act(async () => {
        fireEvent.click(within(row).getByRole('checkbox'))
      })
      await act(async () => {
        fireEvent.click(screen.getByText('Sahə ziyarəti'))
      })
      expect(await screen.findByText(
        'Sahə ziyarəti icazəsini vermək və ya geri almaq hüququnuz yoxdur. Heç nə dəyişmədi.',
      )).toBeTruthy()
    } finally {
      confirm.mockRestore()
    }
  })

  it('an operator holding both rights changes the exceptions', async () => {
    managerRoutes(OK([managerRow('a', 'Aynur Həsənova')]))
    net.routes['GET /api/manager/credential-targets'] = OK([])
    net.routes['GET /api/manager/employees/a'] = OK({
      ...managerRow('a', 'Aynur Həsənova'), email: 'aynur@test.local', deactivatable: true,
    })
    net.routes['PUT /api/manager/employees/a'] = OK({ id: 'a' })
    renderEnforced('Employee', [...TIMEKEEPER, 'field_checkin.grant', 'checkin_rules.override'])

    const save = await openEdit('Aynur Həsənova')
    const c = exceptionControls()
    expect([c.field.disabled, c.photo.disabled, c.qr.disabled, c.fence.disabled]).toEqual([false, false, false, false])
    expect(screen.queryByText(/Bu ayarı dəyişmək hüququnuz yoxdur/)).toBeNull()
    await act(async () => {
      fireEvent.click(c.field)
      fireEvent.change(c.fence, { target: { value: 'on' } })
    })
    await act(async () => {
      fireEvent.click(save)
    })
    await waitFor(() => expect(net.calls.some((c) => c.method === 'PUT')).toBe(true))
    const body = net.calls.find((c) => c.method === 'PUT')!.body as Record<string, unknown>
    expect(body.canFieldCheckIn).toBe(true)
    expect(body.requireGeofenceOverride).toBe(true)
    expect(body.qrlessCheckInOverride).toBe(null)
    expect(body.photoExempt).toBe(false)
  })

  it('the Company administrator keeps the admin’s list and its company tools', async () => {
    adminRoutes(OK({ items: [adminRow('a', 'Aynur Həsənova')], total: 1, page: 1, pageSize: 50 }))
    renderEnforced('Admin', ['employees.view', 'employees.create', 'employees.reset_pin', 'employees.reference_photo'], true)
    expect(await screen.findByText('Aynur Həsənova')).toBeTruthy()
    expect(screen.getByText('Referansları sıfırla')).toBeTruthy()
    expect(net.calls.some((c) => c.path.startsWith('/api/admin/employees'))).toBe(true)
    expect(net.calls.filter((c) => c.path.startsWith('/api/manager/'))).toEqual([])
  })
})
