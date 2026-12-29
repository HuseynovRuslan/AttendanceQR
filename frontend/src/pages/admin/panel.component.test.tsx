// @vitest-environment jsdom
import { act, cleanup, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { MyAccess } from '../../api/me'
import { AccessProvider } from '../../auth/AccessContext'
import { PanelPage } from '../../components/AdminRoute'
import { AdminLayout } from './AdminLayout'
import { MyAreaPage } from './MyAreaPage'

/**
 * The panel as each kind of person sees it (Phase 4) — rendered, not just computed: the real sidebar, the
 * real «Mənim sahəm», the real AccessProvider. Only the network is fake: GET /api/me/access answers with
 * the access below, exactly as the server builds it from the permission model.
 */

const state = vi.hoisted(() => ({
  role: 'Employee' as 'Admin' | 'Manager' | 'Employee',
  access: null as unknown,
  calls: 0,
  features: [] as string[],
  hourlyPending: 0,
}))

vi.mock('../../auth/AuthContext', () => ({
  useAuth: () => ({
    token: 't', isAuthenticated: true, role: state.role, employeeId: 'me', email: 'sinaq@test.local',
    mustChangePin: false, saveToken: () => {}, logout: () => {}, profiles: [], switchProfile: () => {},
  }),
}))
vi.mock('../../api/me', () => ({
  getMyAccess: vi.fn(async () => {
    state.calls++
    return { status: 200, data: state.access }
  }),
}))
vi.mock('../../branding/BrandingContext', () => ({
  FEATURE: { Payroll: 'payroll', Announcements: 'announcements' },
  useBranding: () => ({ displayName: 'Sınaq şirkəti' }),
  useFeatureEnabled: () => true,
}))
vi.mock('../../components/BrandLogo', () => ({ BrandLogo: () => null }))
vi.mock('../../components/NotificationBell', () => ({ NotificationBell: () => null }))
vi.mock('../../api/notifications', () => ({ getSidebarBadges: vi.fn(async () => ({ status: 200, data: null })) }))
// The company's opt-in modules (lib/companyFeatures): none unless a test switches one on.
vi.mock('../../lib/companyFeatures', async (orig) => ({
  ...(await orig<typeof import('../../lib/companyFeatures')>()),
  useCompanyFeature: (key: string) => state.features.includes(key),
}))
const hourly = vi.hoisted(() => ({ count: vi.fn() }))
vi.mock('../../api/hourlyLeave', () => ({ getHourlyLeavePendingCount: hourly.count }))
const visits = vi.hoisted(() => ({ count: vi.fn() }))
vi.mock('../../api/siteVisits', () => ({ getSiteVisitReviewCount: visits.count }))

afterEach(() => {
  cleanup()
  state.calls = 0
  state.features = []
  hourly.count.mockReset()
  visits.count.mockReset()
})

// The permission sets the seeder writes (AccessRoleTemplates.cs).
const ALL = [
  'dashboard.view', 'attendance.view', 'attendance.photos.view', 'attendance.export', 'attendance.correct',
  'attendance.fraud', 'attendance.maintenance', 'employees.view', 'employees.contacts.view', 'employees.create',
  'employees.import', 'employees.update', 'employees.deactivate', 'employees.delete', 'employees.reset_pin',
  'employees.change_phone', 'employees.reinvite', 'employees.salary', 'employees.reference_photo',
  'employees.reset_attendance', 'devices.view', 'devices.approve', 'devices.revoke', 'devices.share_grant',
  'field_checkin.grant', 'checkin_rules.override', 'field_visits.view', 'field_visits.manage', 'field_visits.discard',
  'leaves.view', 'leaves.manage', 'schedules.view', 'schedules.manage', 'schedules.assign', 'payroll.view',
  'payroll.export', 'locations.view', 'locations.create', 'locations.activate', 'locations.update',
  'locations.geofence_manage', 'locations.qr_print', 'locations.qr_invalidate', 'structures.view', 'structures.manage',
  'assignments.view', 'assignments.manage', 'assignments.cross_area', 'roles.manage', 'notifications.staff_alerts',
  'tasks.use', 'holidays.manage', 'positions.manage', 'announcements.manage', 'votes.manage', 'equipment.view',
  'equipment.manage', 'billing.view', 'diag.view',
]
const LEGACY_MANAGER = [
  'dashboard.view', 'attendance.view', 'attendance.photos.view', 'attendance.export', 'attendance.correct',
  'attendance.fraud', 'employees.view', 'employees.contacts.view', 'employees.create', 'employees.update',
  'employees.deactivate', 'devices.view', 'devices.approve', 'devices.revoke', 'devices.share_grant',
  'field_checkin.grant', 'checkin_rules.override', 'field_visits.view', 'field_visits.manage', 'leaves.view',
  'leaves.manage', 'schedules.view', 'schedules.manage', 'schedules.assign', 'payroll.view', 'locations.view',
  'locations.update', 'locations.geofence_manage', 'locations.qr_print', 'notifications.staff_alerts', 'tasks.use',
  'employees.reset_pin', 'employees.change_phone',
]
const OPERATOR = [
  'dashboard.view', 'attendance.view', 'attendance.photos.view', 'attendance.export', 'employees.view',
  'employees.contacts.view', 'employees.create', 'employees.update', 'employees.deactivate', 'employees.reset_pin',
  'employees.change_phone', 'devices.view', 'devices.approve', 'devices.revoke', 'schedules.view', 'schedules.manage',
  'schedules.assign', 'leaves.view', 'leaves.manage', 'locations.view', 'locations.qr_print', 'field_visits.view',
  'field_visits.manage', 'assignments.view', 'notifications.staff_alerts',
]
const TIMEKEEPER = [
  'dashboard.view', 'attendance.view', 'attendance.export', 'employees.view', 'employees.contacts.view',
  'employees.create', 'employees.update', 'employees.reset_pin', 'devices.view', 'devices.approve', 'schedules.view',
  'schedules.manage', 'schedules.assign', 'leaves.view', 'leaves.manage', 'field_visits.view', 'notifications.staff_alerts',
]
const OBSERVER = [
  'dashboard.view', 'attendance.view', 'attendance.export', 'employees.view', 'leaves.view', 'schedules.view',
  'locations.view', 'field_visits.view',
]

const B1 = { id: 'b1', name: 'Mərdəkan filialı', structureId: 's1' }
const B2 = { id: 'b2', name: 'Bilgəh filialı', structureId: 's1' }

function access(
  legacyRole: 'Admin' | 'Manager' | 'Employee',
  perms: string[],
  roleName: string,
  template: string,
  branches: { id: string; name: string; structureId: string | null }[],
  scope: 'Company' | 'Structure' | 'Branch' = 'Branch',
): MyAccess {
  return {
    mode: 'Shadow',
    legacyRole,
    panel: true,
    companyAdmin: legacyRole === 'Admin',
    permissions: perms.map((key) => ({ key, label: key, company: scope === 'Company', locationIds: [] })),
    assignments: [{
      roleId: template, roleName, template, scope,
      structureId: scope === 'Structure' ? 's1' : null,
      structureName: scope === 'Structure' ? 'Aeroport yolu' : null,
      locationIds: scope === 'Branch' ? branches.map((b) => b.id) : [],
    }],
    branches,
  }
}

async function renderPanel(role: 'Admin' | 'Manager' | 'Employee', a: MyAccess, path = '/admin/my-area') {
  state.role = role
  state.access = a
  const view = render(
    <MemoryRouter initialEntries={[path]}>
      <AccessProvider>
        <Routes>
          <Route path="/admin" element={<AdminLayout />}>
            <Route path="my-area" element={<PanelPage path="my-area"><MyAreaPage /></PanelPage>} />
            <Route path="employees" element={<PanelPage path="employees"><div>İŞÇİ SİYAHISI AÇILDI</div></PanelPage>} />
            <Route path="today" element={<PanelPage path="today"><div>DAVAMİYYƏT AÇILDI</div></PanelPage>} />
          </Route>
        </Routes>
      </AccessProvider>
    </MemoryRouter>,
  )
  await waitFor(() => expect(state.calls).toBeGreaterThan(0))
  await screen.findByText(/sinaq@test\.local/)
  return view
}

/** The links the sidebar offers today, and the greyed «Keçiddən sonra açılacaq» items under them. */
function sidebar(container: HTMLElement) {
  const nav = container.querySelector('.sidebar-nav')!
  const links = [...nav.querySelectorAll('a.nav-item')].map((a) => a.textContent!.trim())
  const later = [...nav.querySelectorAll('.nav-later .nav-item')].map((d) => d.textContent!.trim())
  const hrefs = Object.fromEntries([...nav.querySelectorAll('a.nav-item')].map((a) => [a.textContent!.trim(), a.getAttribute('href')]))
  return { links, later, hrefs }
}

describe('the menu of somebody whose panel comes from a new role', () => {
  it('a structure operator: their area and the assignments page now, the daily pages after the switch', async () => {
    const { container } = await renderPanel('Employee', access('Employee', OPERATOR, 'Struktur operatoru', 'structure_operator', [B1, B2], 'Structure'))
    await waitFor(() => expect(sidebar(container).links).toContain('Səlahiyyətlər'))
    const { links, later } = sidebar(container)
    expect(links).toEqual(['Mənim sahəm', 'Səlahiyyətlər'])
    for (const page of ['Bugünkü davamiyyət', 'İşçilər', 'PIN sıfırlama', 'Cihazlar', 'Növbələr', 'Filiallar'])
      expect(later).toContain(page)
    // Never what their role does not carry.
    for (const page of ['Maaş', 'Abunəlik', 'Vəzifələr', 'Tapşırıqlar', 'Qeyri-iş günləri'])
      expect([...links, ...later]).not.toContain(page)
  })

  it('a timekeeper: their area only, no assignments page', async () => {
    const { container } = await renderPanel('Employee', access('Employee', TIMEKEEPER, 'Tabelçi', 'timekeeper', [B1]))
    await waitFor(() => expect(sidebar(container).later.length).toBeGreaterThan(0))
    const { links, later } = sidebar(container)
    expect(links).toEqual(['Mənim sahəm'])
    for (const page of ['Bugünkü davamiyyət', 'İşçilər', 'PIN sıfırlama', 'Növbələr'])
      expect(later).toContain(page)
    for (const page of ['Səlahiyyətlər', 'Filiallar', 'Maaş'])
      expect([...links, ...later]).not.toContain(page)
    // The built-in role under its English name (lib/roleNames), 2026-11-12.
    expect(container.textContent).toContain('Timekeeper')
    expect(container.textContent).not.toContain('Tabelçi')
    expect(container.textContent).toContain('Mərdəkan filialı')
  })

  it('an observer: only screens that look — nothing that changes a person', async () => {
    const { container } = await renderPanel('Employee', access('Employee', OBSERVER, 'Müşahidəçi', 'observer', [B1, B2]))
    await waitFor(() => expect(sidebar(container).later.length).toBeGreaterThan(0))
    const { links, later } = sidebar(container)
    expect(links).toEqual(['Mənim sahəm'])
    for (const page of ['Bugünkü davamiyyət', 'İşçilər', 'Hesabat', 'Filiallar'])
      expect(later).toContain(page)
    for (const page of ['PIN sıfırlama', 'Cihazlar', 'Səlahiyyətlər', 'Maaş', 'Tapşırıqlar'])
      expect([...links, ...later]).not.toContain(page)
  })
})

describe('an observer cannot edit', () => {
  it('opening the staff list says it opens after the switch — the list itself is not rendered', async () => {
    await renderPanel('Employee', access('Employee', OBSERVER, 'Müşahidəçi', 'observer', [B1]), '/admin/employees')
    expect(await screen.findByText('Bu bölmə keçiddən sonra açılacaq')).toBeTruthy()
    expect(screen.queryByText('İŞÇİ SİYAHISI AÇILDI')).toBeNull()
  })

  it('a page the role does not carry at all is refused, not promised', async () => {
    // An observer's role has no attendance-correction screen; «today» it carries, so pick one it lacks.
    await renderPanel('Employee', { ...access('Employee', ['dashboard.view'], 'Baxış', 'observer', [B1]) }, '/admin/today')
    expect(await screen.findByText('Bu səhifəyə icazəniz yoxdur')).toBeTruthy()
    expect(screen.queryByText('DAVAMİYYƏT AÇILDI')).toBeNull()
  })
})

describe('today’s admins and managers keep their panel', () => {
  it('an admin: every company page, nothing «after the switch»', async () => {
    const { container } = await renderPanel('Admin', access('Admin', ALL, 'Şirkət administratoru', 'company_admin', [B1, B2], 'Company'))
    await waitFor(() => expect(sidebar(container).links).toContain('Abunəlik'))
    const { links, later } = sidebar(container)
    for (const page of ['İdarəetmə paneli', 'Tapşırıqlar', 'Elanlar', 'Bugünkü davamiyyət', 'İşçilər', 'Məzuniyyət / İcazə',
      'Vəzifələr', 'Kompüter inventarizasiyası', 'Maaş', 'Filiallar', 'Qeyri-iş günləri', 'Səlahiyyətlər', 'Abunəlik', 'Mənim sahəm'])
      expect(links).toContain(page)
    expect(later).toEqual([])
  })

  it('a branch manager: the one staff list, their pages, none of the company-wide ones', async () => {
    const { container } = await renderPanel('Manager', access('Manager', LEGACY_MANAGER, 'Filial meneceri (köhnə qayda)', 'legacy_manager', [B1]))
    await waitFor(() => expect(sidebar(container).links).toContain('İşçilər'))
    const { links, later, hrefs } = sidebar(container)
    for (const page of ['İdarəetmə paneli', 'Tapşırıqlar', 'Bugünkü davamiyyət', 'İşçilər', 'Məzuniyyət / İcazə', 'Maaş',
      'Filiallar', 'Növbələr', 'PIN sıfırlama', 'Cihazlar', 'Mənim sahəm'])
      expect(links).toContain(page)
    for (const page of ['Vəzifələr', 'Abunəlik', 'Qeyri-iş günləri', 'Səlahiyyətlər', 'Elanlar', 'Kompüter inventarizasiyası'])
      expect(links).not.toContain(page)
    expect(hrefs['İşçilər']).toBe('/admin/employees')
    expect(hrefs['Məzuniyyət / İcazə']).toBe('/admin/leaves')
    expect(later).toEqual([])
  })

  it('a manager opens the staff list itself, not a promise', async () => {
    await renderPanel('Manager', access('Manager', LEGACY_MANAGER, 'Filial meneceri (köhnə qayda)', 'legacy_manager', [B1]), '/admin/employees')
    expect(await screen.findByText('İŞÇİ SİYAHISI AÇILDI')).toBeTruthy()
  })
})

describe('a role or a branch given or taken shows without signing out', () => {
  it('the next return to the tab re-reads access: a new branch and the assignments page appear', async () => {
    const { container } = await renderPanel('Employee', access('Employee', TIMEKEEPER, 'Tabelçi', 'timekeeper', [B1]))
    await waitFor(() => expect(container.textContent).toContain('Mərdəkan filialı'))
    expect(sidebar(container).links).not.toContain('Səlahiyyətlər')
    expect(container.textContent).not.toContain('Bilgəh filialı')

    // An admin makes them an operator of the structure, both branches included.
    state.access = access('Employee', OPERATOR, 'Struktur operatoru', 'structure_operator', [B1, B2], 'Structure')
    Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => 'visible' })
    await act(async () => {
      document.dispatchEvent(new Event('visibilitychange'))
    })

    await waitFor(() => expect(sidebar(container).links).toContain('Səlahiyyətlər'))
    expect(container.textContent).toContain('Bilgəh filialı')
    expect(container.textContent).toContain('Structure Manager')
    expect(container.textContent).not.toContain('Struktur operatoru')
  })

  it('taken away, the panel narrows again on the next read', async () => {
    const { container } = await renderPanel('Employee', access('Employee', OPERATOR, 'Struktur operatoru', 'structure_operator', [B1, B2], 'Structure'))
    await waitFor(() => expect(sidebar(container).links).toContain('Səlahiyyətlər'))

    state.access = access('Employee', TIMEKEEPER, 'Tabelçi', 'timekeeper', [B1])
    Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => 'visible' })
    await act(async () => {
      document.dispatchEvent(new Event('visibilitychange'))
    })

    await waitFor(() => expect(sidebar(container).links).not.toContain('Səlahiyyətlər'))
    expect(container.textContent).not.toContain('Bilgəh filialı')
  })
})

describe('a company switched to Enforced: the permission model opens the panel', () => {
  const enforced = (a: MyAccess, over: Partial<MyAccess> = {}): MyAccess => ({ ...a, mode: 'Enforced', ...over })

  it('a timekeeper: their daily pages are links now, and nothing waits «after the switch»', async () => {
    const { container } = await renderPanel('Employee', enforced(access('Employee', TIMEKEEPER, 'Tabelçi', 'timekeeper', [B1])))
    await waitFor(() => expect(sidebar(container).links).toContain('İşçilər'))
    const { links, later } = sidebar(container)
    expect(later).toEqual([])
    for (const page of ['Mənim sahəm', 'Bugünkü davamiyyət', 'İşçilər', 'PIN sıfırlama', 'Növbələr', 'Cihazlar'])
      expect(links).toContain(page)
    for (const page of ['Səlahiyyətlər', 'Filiallar', 'Maaş', 'Abunəlik', 'Vəzifələr', 'Toplu əlavə'])
      expect(links).not.toContain(page)
  })

  it('an observer opens the staff list itself now — to read it', async () => {
    await renderPanel('Employee', enforced(access('Employee', OBSERVER, 'Müşahidəçi', 'observer', [B1])), '/admin/employees')
    expect(await screen.findByText('İŞÇİ SİYAHISI AÇILDI')).toBeTruthy()
  })

  it('a company-wide observer is still an observer: no company page opens', async () => {
    const { container } = await renderPanel('Employee', enforced(access('Employee', OBSERVER, 'Müşahidəçi', 'observer', [B1, B2], 'Company')))
    await waitFor(() => expect(sidebar(container).links).toContain('İşçilər'))
    const { links } = sidebar(container)
    for (const page of ['Elanlar', 'Abunəlik', 'Vəzifələr', 'Qeyri-iş günləri', 'Ayın işçisi', 'Kompüter inventarizasiyası', 'Toplu əlavə'])
      expect(links).not.toContain(page)
  })

  it('a refusal says the role does not reach it — no promise of a switch that has happened', async () => {
    await renderPanel('Employee', enforced(access('Employee', ['dashboard.view'], 'Baxış', 'observer', [B1])), '/admin/today')
    expect(await screen.findByText('Bu səhifəyə icazəniz yoxdur')).toBeTruthy()
    expect(screen.getByText(/Rolunuz bu bölməni əhatə etmir/)).toBeTruthy()
    expect(screen.queryByText('Bu bölmə keçiddən sonra açılacaq')).toBeNull()
  })

  it('today’s admin and manager see the menu they saw before the switch', async () => {
    const people = [
      ['Admin', ALL, 'Şirkət administratoru', 'company_admin', 'Company'],
      ['Manager', LEGACY_MANAGER, 'Filial meneceri (köhnə qayda)', 'legacy_manager', 'Branch'],
    ] as const
    for (const [role, perms, name, template, scope] of people) {
      const before = await renderPanel(role, access(role, [...perms], name, template, [B1], scope))
      await waitFor(() => expect(sidebar(before.container).links.length).toBeGreaterThan(3))
      const menuBefore = sidebar(before.container).links
      cleanup()
      const after = await renderPanel(role, enforced(access(role, [...perms], name, template, [B1], scope)))
      await waitFor(() => expect(sidebar(after.container).links.length).toBeGreaterThan(3))
      expect(sidebar(after.container).links).toEqual(menuBefore)
      cleanup()
    }
  })
})

describe('an opt-in module in the menu', () => {
  const asEnforced = (a: MyAccess): MyAccess => ({ ...a, mode: 'Enforced' })
  function hourlyLink(container: HTMLElement) {
    return container.querySelector('.sidebar-nav a.nav-item[href="/admin/hourly-leaves"]')
  }

  it('hourly leave stays out of the menu, «Mənim sahəm» and the network while the company does not have it', async () => {
    const { container } = await renderPanel('Admin', access('Admin', ALL, 'Şirkət administratoru', 'company_admin', [B1, B2], 'Company'))
    await waitFor(() => expect(sidebar(container).links).toContain('Abunəlik'))
    expect(hourlyLink(container)).toBeNull()
    expect(screen.queryAllByText('Saatlıq icazələr')).toEqual([])
    expect(hourly.count).not.toHaveBeenCalled()
  })

  it('switched on: an admin and a branch manager get the row, with what waits on them as its badge', async () => {
    state.features = ['hourly_leave']
    hourly.count.mockResolvedValue({ status: 200, data: { count: 3 } })
    for (const [role, perms, name, template, scope] of [
      ['Admin', ALL, 'Şirkət administratoru', 'company_admin', 'Company'],
      ['Manager', LEGACY_MANAGER, 'Filial meneceri (köhnə qayda)', 'legacy_manager', 'Branch'],
    ] as const) {
      const { container } = await renderPanel(role, access(role, [...perms], name, template, [B1], scope))
      await waitFor(() => expect(hourlyLink(container)?.textContent).toBe('Saatlıq icazələr3'))
      cleanup()
    }
    expect(hourly.count).toHaveBeenCalled()
  })

  it('switched on, but a role without the leave register gets neither the row nor the request', async () => {
    state.features = ['hourly_leave']
    hourly.count.mockResolvedValue({ status: 200, data: { count: 3 } })
    const { container } = await renderPanel('Employee', asEnforced(access('Employee', ['attendance.view', 'employees.view'], 'Müşahidəçi', 'observer', [B1])))
    await waitFor(() => expect(sidebar(container).links.length).toBeGreaterThan(0))
    expect(hourlyLink(container)).toBeNull()
    expect(hourly.count).not.toHaveBeenCalled()
  })

  function visitsLink(container: HTMLElement) {
    return container.querySelector('.sidebar-nav a.nav-item[href="/admin/site-visits"]')
  }

  it('site visits stay out of the menu and the network while the company does not have them', async () => {
    const { container } = await renderPanel('Admin', access('Admin', ALL, 'Şirkət administratoru', 'company_admin', [B1, B2], 'Company'))
    await waitFor(() => expect(sidebar(container).links).toContain('Abunəlik'))
    expect(visitsLink(container)).toBeNull()
    expect(visits.count).not.toHaveBeenCalled()
  })

  it('switched on: the row sits beside the field tasks, with the visits waiting on a decision as its badge', async () => {
    state.features = ['site_visits']
    visits.count.mockResolvedValue({ status: 200, data: { count: 2 } })
    for (const [role, perms, name, template, scope] of [
      ['Admin', ALL, 'Şirkət administratoru', 'company_admin', 'Company'],
      ['Manager', LEGACY_MANAGER, 'Filial meneceri (köhnə qayda)', 'legacy_manager', 'Branch'],
    ] as const) {
      const { container } = await renderPanel(role, access(role, [...perms], name, template, [B1], scope))
      await waitFor(() => expect(visitsLink(container)?.textContent).toBe('Ziyarət qeydləri2'))
      // The old field-task screen is untouched and stays where it was.
      expect(sidebar(container).links).toContain('Sahə ziyarətləri')
      cleanup()
    }
  })

  it('switched on, but a role without the field-visit right gets neither the row nor the request', async () => {
    state.features = ['site_visits']
    visits.count.mockResolvedValue({ status: 200, data: { count: 2 } })
    const { container } = await renderPanel('Employee', asEnforced(access('Employee', ['attendance.view', 'employees.view'], 'Müşahidəçi', 'observer', [B1])))
    await waitFor(() => expect(sidebar(container).links.length).toBeGreaterThan(0))
    expect(visitsLink(container)).toBeNull()
    expect(visits.count).not.toHaveBeenCalled()
  })
})

describe('the HR module in the menu (HR Faza 1A)', () => {
  const HR = ['hr.profile.view', 'hr.profile.manage']
  const hrLink = (container: HTMLElement) => container.querySelector('.sidebar-nav a.nav-item[href="/admin/hr"]')

  it('stays out of the menu while the company does not have it — even for the company administrator', async () => {
    const { container } = await renderPanel('Admin', access('Admin', [...ALL, ...HR], 'Şirkət administratoru', 'company_admin', [B1, B2], 'Company'))
    await waitFor(() => expect(sidebar(container).links).toContain('Abunəlik'))
    expect(hrLink(container)).toBeNull()
    // Nor on «Mənim sahəm»: no link to the page anywhere. (The rights the role carries are still listed there, under
    // their own group — a role holds them whether or not the company has the module.)
    expect(container.querySelectorAll('a[href="/admin/hr"]')).toHaveLength(0)
    expect(screen.queryByRole('link', { name: 'HR məlumatları' })).toBeNull()
  })

  it('switched on: the admin gets the row under the people, a branch manager does not', async () => {
    state.features = ['hr_leave']
    const admin = await renderPanel('Admin', access('Admin', [...ALL, ...HR], 'Şirkət administratoru', 'company_admin', [B1, B2], 'Company'))
    await waitFor(() => expect(hrLink(admin.container)?.textContent).toBe('HR məlumatları'))
    const { links } = sidebar(admin.container)
    expect(links.indexOf('HR məlumatları')).toBe(links.indexOf('İşçilər') + 1)
    cleanup()

    const manager = await renderPanel('Manager', access('Manager', LEGACY_MANAGER, 'Filial meneceri (köhnə qayda)', 'legacy_manager', [B1]))
    await waitFor(() => expect(sidebar(manager.container).links).toContain('İşçilər'))
    expect(hrLink(manager.container)).toBeNull()
    expect(sidebar(manager.container).later).not.toContain('HR məlumatları')
  })

  it('switched on in Enforced: the Company administrator only — not somebody else holding the HR right', async () => {
    state.features = ['hr_leave']
    const enforced = (a: MyAccess): MyAccess => ({ ...a, mode: 'Enforced' })
    const admin = await renderPanel('Admin', enforced(access('Admin', [...ALL, ...HR], 'Şirkət administratoru', 'company_admin', [B1, B2], 'Company')))
    await waitFor(() => expect(hrLink(admin.container)).not.toBeNull())
    cleanup()

    // A company-wide role that somehow carries the HR right but is not the Company administrator: the server keeps the
    // endpoints to that role, so the menu does not offer a page that would refuse.
    const other = await renderPanel('Admin', enforced({
      ...access('Admin', [...TIMEKEEPER, ...HR], 'Tabelçi', 'timekeeper', [B1, B2], 'Company'),
      companyAdmin: false,
    }))
    await waitFor(() => expect(sidebar(other.container).links.length).toBeGreaterThan(0))
    expect(hrLink(other.container)).toBeNull()
  })
})
