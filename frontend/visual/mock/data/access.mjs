import { bakuIso } from '../clock.mjs'
import { FEATURES } from './company.mjs'
import { guid } from './random.mjs'

/** The permission model as the backend defines it (AccessPermissions.cs, AccessRoleTemplates.cs), copied word for word. */

const LABELS = {
  'dashboard.view': 'İdarəetmə paneli', 'attendance.view': 'Davamiyyəti görmək', 'attendance.photos.view': 'Giriş şəkillərini görmək', 'attendance.export': 'Excel çıxarışları',
  'attendance.correct': 'Davamiyyətə əl ilə düzəliş', 'attendance.fraud': 'Saxtakarlıq: günü ləğv etmək, foto xəbərdarlığı', 'attendance.maintenance': 'Xülasələri yenidən hesablamaq',
  'attendance.self_correction.approve': 'Öz düzəlişini təsdiqləmək', 'employees.view': 'İşçiləri görmək', 'employees.contacts.view': 'Telefon və e-poçtu görmək', 'employees.create': 'İşçi əlavə etmək',
  'employees.import': 'Toplu idxal və dəvət', 'employees.update': 'İşçi məlumatlarını dəyişmək', 'employees.deactivate': 'İşdən çıxartmaq və qaytarmaq', 'employees.delete': 'İşçini silmək',
  'employees.reset_pin': 'PIN sıfırlamaq', 'employees.change_phone': 'Giriş nömrəsini dəyişmək', 'employees.reinvite': 'Dəvət linkini yeniləmək', 'employees.salary': 'Maaşı təyin etmək',
  'employees.reference_photo': 'İstinad şəklini sıfırlamaq', 'employees.reset_attendance': 'Davamiyyət tarixçəsini silmək', 'devices.view': 'Bağlı telefonları görmək',
  'devices.approve': 'Yeni telefon tələbini təsdiqləmək', 'devices.revoke': 'Telefonu ləğv etmək', 'devices.share_grant': 'Ortaq telefon icazəsi', 'field_checkin.grant': 'Səyyar giriş hüququ vermək',
  'checkin_rules.override': 'Fərdi QR-siz / GPS / foto istisnası', 'field_visits.view': 'Sahə ziyarətlərini görmək', 'field_visits.manage': 'Sahə ziyarətlərini idarə etmək',
  'field_visits.discard': 'Tamamlanmış ziyarəti silmək', 'leaves.view': 'Məzuniyyətləri görmək', 'leaves.manage': 'Məzuniyyət yazmaq', 'schedules.view': 'Növbələri görmək',
  'schedules.manage': 'Növbə yaratmaq və dəyişmək', 'schedules.assign': 'Növbə təyin etmək', 'payroll.view': 'Maaş cədvəli', 'payroll.export': 'Maaş Excel-i', 'locations.view': 'Filialları görmək',
  'locations.create': 'Filial yaratmaq', 'locations.activate': 'Filialı aktivləşdirmək və silmək', 'locations.update': 'Filial ayarları (ad, saat, günlər)',
  'locations.geofence_manage': 'GPS dairəsi, QR-siz rejim, GPS divarı', 'locations.qr_print': 'QR posterini çap etmək', 'locations.qr_invalidate': 'QR-u etibarsız etmək',
  'structures.view': 'Strukturları görmək', 'structures.manage': 'Strukturları idarə etmək', 'assignments.view': 'Kimin hansı hüququ olduğunu görmək', 'assignments.manage': 'Rol təyin etmək',
  'assignments.cross_area': 'Başqa sahənin işçisinə rol vermək', 'roles.manage': 'Rolları idarə etmək', 'requests.create': 'Müraciət yaratmaq', 'requests.decide': 'Müraciəti təsdiqləmək və rədd etmək',
  'requests.view': 'Müraciətləri görmək', 'notifications.staff_alerts': 'İşçi problemi bildirişləri', 'tasks.use': 'Tapşırıqlar lövhəsi', 'holidays.manage': 'Bayram və qeyri-iş günləri',
  'positions.manage': 'Vəzifə kataloqu', 'announcements.manage': 'Elanlar', 'votes.manage': '«Ayın işçisi»', 'equipment.view': 'Kompüter reyestrini görmək',
  'equipment.manage': 'Kompüter reyestrini idarə etmək', 'billing.view': 'Abunə və ödənişlər', 'diag.view': 'Diaqnostika',
}
const COMPANY_ONLY = new Set(['attendance.maintenance', 'employees.reset_attendance', 'locations.create', 'locations.activate', 'structures.manage', 'roles.manage', 'assignments.cross_area', 'holidays.manage', 'positions.manage', 'announcements.manage', 'votes.manage', 'equipment.view', 'equipment.manage', 'billing.view', 'diag.view'])
const META = new Set(['assignments.view', 'assignments.manage', 'assignments.cross_area', 'roles.manage'])
const ALL = Object.keys(LABELS)
const words = (s) => s.trim().split(/\s+/)

const TEMPLATES = [
  { key: 'company_admin', name: 'Şirkət administratoru', description: 'Şirkət üzrə bütün hüquqlar. Silinmir və dəyişdirilmir — hesab bərpasının yolu budur.', isLocked: true, isLegacy: false, permissions: ALL },
  {
    key: 'legacy_manager', name: 'Filial meneceri (köhnə qayda)', description: 'Bugünkü menecer hüquqları, öz filiallarında. Keçid rolu: adamlar yeni rollara keçdikcə boşalır.', isLocked: true, isLegacy: true,
    permissions: words(`dashboard.view attendance.view attendance.photos.view attendance.export attendance.correct attendance.fraud employees.view employees.contacts.view employees.create employees.update
      employees.deactivate devices.view devices.approve devices.revoke devices.share_grant field_checkin.grant checkin_rules.override field_visits.view field_visits.manage leaves.view leaves.manage schedules.view
      schedules.manage schedules.assign payroll.view locations.view locations.update locations.geofence_manage locations.qr_print notifications.staff_alerts tasks.use requests.create requests.view`),
  },
  { key: 'pin_helper', name: 'PIN köməkçisi', description: 'Şirkətin istənilən adi işçisinə yeni PIN və ya giriş nömrəsi (bugünkü menecer imkanı).', isLocked: true, isLegacy: true, permissions: ['employees.reset_pin', 'employees.change_phone'] },
  {
    key: 'structure_operator', name: 'Struktur operatoru', description: 'Strukturun bütün filiallarında gündəlik kompüter işləri: işçilər, növbələr, PIN, telefon təsdiqi, hesabatlar.', isLocked: false, isLegacy: false,
    permissions: words(`dashboard.view attendance.view attendance.photos.view attendance.export employees.view employees.contacts.view employees.create employees.update employees.deactivate employees.reset_pin
      employees.change_phone devices.view devices.approve devices.revoke schedules.view schedules.manage schedules.assign leaves.view leaves.manage locations.view locations.qr_print field_visits.view
      field_visits.manage assignments.view notifications.staff_alerts requests.create requests.decide requests.view`),
  },
  {
    key: 'timekeeper', name: 'Tabelçi', description: 'Təyin olunduğu filiallarda: işçilər, PIN, növbələr, davamiyyəti izləmək, hesabatlar.', isLocked: false, isLegacy: false,
    permissions: words(`dashboard.view attendance.view attendance.export employees.view employees.contacts.view employees.create employees.update employees.reset_pin devices.view devices.approve schedules.view
      schedules.manage schedules.assign leaves.view leaves.manage field_visits.view notifications.staff_alerts requests.create requests.view`),
  },
  { key: 'observer', name: 'Müşahidəçi', description: 'Yalnız baxır: davamiyyət, hesabatlar, filialların vəziyyəti. Heç nə dəyişmir.', isLocked: false, isLegacy: false, permissions: words('dashboard.view attendance.view attendance.export employees.view leaves.view schedules.view locations.view field_visits.view requests.view') },
]
const template = (key) => TEMPLATES.find((t) => t.key === key)
const roleId = (key) => guid(`role:${key}`)

export const catalogue = () => ({
  permissions: ALL.map((key) => ({ key, label: LABELS[key], companyOnly: COMPANY_ONLY.has(key), meta: META.has(key) })),
  templates: TEMPLATES.map(({ permissions: _, ...t }) => t),
})

/** What each harness role is, in the shape of GET /api/me/access. `branches` are the ones the person may see. */
export function myAccess(role, { branches, structureIdOf }) {
  const ids = branches.map((b) => b.id)
  const area = (key, company) => template(key).permissions.map((p) => ({ key: p, label: LABELS[p], company, locationIds: company ? [] : ids }))
  const common = { panel: true, branches: branches.map((b) => ({ id: b.id, name: b.name, structureId: structureIdOf(b.id) })), roleHierarchy: true, features: FEATURES }
  const held = (key, scope) => [{ roleId: roleId(key), roleName: template(key).name, template: key, scope, structureId: null, structureName: null, locationIds: scope === 'Company' ? [] : ids }]
  if (role === 'admin') return { ...common, mode: 'Shadow', legacyRole: 'Admin', companyAdmin: true, permissions: area('company_admin', true), assignments: held('company_admin', 'Company'), displayRole: 'companyAdmin' }
  if (role === 'manager') return { ...common, mode: 'Legacy', legacyRole: 'Manager', companyAdmin: false, permissions: area('legacy_manager', false), assignments: held('legacy_manager', 'Branch'), displayRole: 'manager' }
  if (role === 'restricted') return { ...common, mode: 'Enforced', legacyRole: 'Employee', companyAdmin: false, permissions: area('timekeeper', false), assignments: held('timekeeper', 'Branch'), displayRole: 'timekeeper' }
  return { ...common, panel: false, branches: [], mode: 'Shadow', legacyRole: 'Employee', companyAdmin: false, permissions: [], assignments: [], displayRole: 'employee' }
}

// ── the «Rollar və icazələr» page ────────────────────────────────────────────────────────────────────────────

export function assignments(people, structures, admin) {
  const bySeat = new Map(people.map((p) => [p.seat, p]))
  const row = (seat, key, scope, area, extra = {}) => {
    const p = bySeat.get(seat)
    return p ? [{
      id: guid(`assignment:${seat}:${key}`), employeeId: p.id, employeeName: p.fullName, employeeHome: p.locationName, roleId: roleId(key), roleName: key === 'warehouse' ? 'Anbar nəzarətçisi' : template(key).name,
      templateKey: key === 'warehouse' ? null : key, scope, structureId: null, locationId: null, area: scope === 'Company' ? area : `${scope === 'Structure' ? 'Struktur' : 'Filial'}: ${area}`, system: template(key)?.isLegacy === true || key === 'company_admin',
      createdAtUtc: bakuIso('2026-11-12', '10:40'), createdByName: admin.fullName, revokedAtUtc: null, revokedByName: null, canRevoke: template(key)?.isLegacy !== true && key !== 'company_admin', ...extra,
    }] : []
  }
  const [city, region] = structures
  return [
    ...row('0:0', 'company_admin', 'Company', 'Bütün şirkət'),
    ...['1:0', '2:0', '5:0', '6:0'].flatMap((seat) => row(seat, 'legacy_manager', 'Branch', bySeat.get(seat)?.locationName ?? '', { locationId: bySeat.get(seat)?.locationId ?? null })),
    ...(city ? row('0:2', 'structure_operator', 'Structure', city.name, { structureId: city.id }) : []),
    ...(region ? row('6:3', 'structure_operator', 'Structure', region.name, { structureId: region.id }) : []),
    ...row('3:0', 'timekeeper', 'Branch', bySeat.get('3:0')?.locationName ?? '', { locationId: bySeat.get('3:0')?.locationId ?? null }),
    ...row('0:6', 'observer', 'Company', 'Bütün şirkət'),
    ...row('1:1', 'warehouse', 'Branch', bySeat.get('1:1')?.locationName ?? '', { locationId: bySeat.get('1:1')?.locationId ?? null }),
  ]
}

export function roles(rows) {
  const count = (id) => rows.filter((a) => a.roleId === id && !a.revokedAtUtc).length
  const own = { id: roleId('warehouse'), name: 'Anbar nəzarətçisi', description: 'Anbarın davamiyyəti və avadanlığı', templateKey: null, isLocked: false, isLegacy: false, permissions: ['attendance.view', 'employees.view', 'leaves.view'], archived: false }
  return [
    ...TEMPLATES.map((t) => ({ id: roleId(t.key), name: t.name, description: t.description, templateKey: t.key, isLocked: t.isLocked, isLegacy: t.isLegacy, permissions: t.permissions, archived: false })), own,
  ].map((r) => ({ ...r, activeAssignments: count(r.id) }))
}

export function personAccess(person, rows) {
  const mine = rows.filter((a) => a.employeeId === person.id)
  const permissions = new Map()
  for (const a of mine) {
    const keys = a.templateKey ? template(a.templateKey).permissions : ['attendance.view', 'employees.view', 'leaves.view']
    for (const key of keys) {
      const p = permissions.get(key) ?? { key, label: LABELS[key], company: false, branches: [] }
      if (a.scope === 'Company') p.company = true
      else p.branches.push(a.area)
      permissions.set(key, p)
    }
  }
  return { employeeId: person.id, fullName: person.fullName, isOperator: false, assignments: mine, permissions: [...permissions.values()] }
}

export function assignable(person, locations, structures, structureIdOf) {
  const grantable = TEMPLATES.filter((t) => !t.isLegacy)
  return {
    employeeActive: person?.isActive ?? true, reason: null,
    roles: grantable.map((t) => ({ roleId: roleId(t.key), name: t.name, templateKey: t.key, company: true, structureIds: t.key === 'company_admin' ? [] : structures.map((s) => s.id), locationIds: t.key === 'company_admin' ? [] : locations.map((l) => l.id) })),
    structures: structures.map(({ id, name }) => ({ id, name })), branches: locations.map((l) => ({ id: l.id, name: l.name, structureId: structureIdOf(l.id) })),
  }
}

/** Who carries a role name on the staff list; plain staff are not sent. */
export const roleLabels = (rows) => ({
  hierarchy: true,
  labels: [...new Map(rows.map((a) => [a.employeeId, { id: a.employeeId, role: { company_admin: 'companyAdmin', legacy_manager: 'manager', structure_operator: 'structureManager', timekeeper: 'timekeeper' }[a.templateKey] ?? 'employee' }])).values()],
})
