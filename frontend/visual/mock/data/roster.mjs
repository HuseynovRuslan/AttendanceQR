import { bakuIso, minutesAgo, TODAY } from '../clock.mjs'
import { guid, pick, randInt } from './random.mjs'

/** People as the API shows them: the list row, the full card, the branch manager's card, and the counters. */

const PHONES = ['iPhone · Safari', 'Android · Chrome', 'Android · QRLog tətbiqi', 'iPhone · QRLog tətbiqi', 'Android · Samsung Internet']
const phoneOf = (p) => pick(`phone:${p.seat}`, PHONES)

/** AdminEmployeeRow — a line of the staff list. */
export function listRow(p, locationName) {
  return {
    id: p.id, fullName: p.fullName, fatherName: p.fatherName, position: p.position, paperEmployer: p.paperEmployer, paperSite: p.paperSite,
    birthYear: p.birthDate ? Number(p.birthDate.slice(0, 4)) : null, birthDate: p.birthDate, workStart: p.ownHours?.start ?? null, workEnd: p.ownHours?.end ?? null,
    canFieldCheckIn: p.canFieldCheckIn, canShareDevice: p.canShareDevice, panelOnly: false, scheduleId: p.shift?.id ?? null, scheduleName: p.shift?.name ?? null,
    workCycleDays: p.cycle?.days ?? null, workCycleOnDays: p.cycle?.on ?? null, phoneNumber: p.phoneNumber, role: p.role, locationId: p.locationId,
    locationName: p.locationName, managedLocationIds: p.managedLocationIds, managedLocationNames: p.managedLocationIds.map(locationName),
    isActive: p.isActive, activated: p.activated, mustChangePin: p.mustChangePin, lastActiveAtUtc: p.lastActiveAtUtc, pushEnabled: p.pushEnabled,
    hasDevice: p.hasDevice, deviceLabel: p.hasDevice ? phoneOf(p) : null, boundAtUtc: p.hasDevice ? p.createdAtUtc : null, deviceCount: p.hasDevice ? randInt(`devices:${p.seat}`, 1, 2) : 0,
  }
}

/** AdminEmployee — one person in full, what the form and the profile read. */
export function fullCard(p, locationName) {
  return {
    ...listRow(p, locationName), firstName: p.firstName, lastName: p.lastName, email: p.role === 'Admin' ? 'admin@example.com' : null,
    monthlySalary: p.monthlySalary, photoExempt: p.photoExempt, qrlessCheckInOverride: null, requireGeofenceOverride: null, workCycleAnchor: p.cycle?.anchor ?? null,
    consentAcceptedAtUtc: p.activated ? p.createdAtUtc : null, createdAtUtc: p.createdAtUtc,
    activationChange: p.isActive ? null : { deactivated: true, atUtc: bakuIso('2026-12-08', '15:12'), byName: 'Nərmin Cəfərova', bySupport: false },
  }
}

/** ManagerEmployee — the same person on a branch manager's or a timekeeper's screen (no salary, no role). */
export function managerCard(p, me) {
  const manageable = p.id !== me.id && p.role === 'Employee'
  return {
    id: p.id, isSelf: p.id === me.id, manageable, credentialsManageable: manageable, isColleague: p.role === 'Manager' && p.id !== me.id, deactivatable: manageable,
    activationChange: p.isActive ? null : { deactivated: true, atUtc: bakuIso('2026-12-08', '15:12'), byName: 'Nərmin Cəfərova', bySupport: false },
    fullName: p.fullName, firstName: p.firstName, lastName: p.lastName, fatherName: p.fatherName, position: p.position, paperEmployer: p.paperEmployer, paperSite: p.paperSite,
    phoneNumber: p.phoneNumber, email: null, locationId: p.locationId, locationName: p.locationName, birthDate: p.birthDate, birthYear: p.birthDate ? Number(p.birthDate.slice(0, 4)) : null,
    workStart: p.ownHours?.start ?? null, workEnd: p.ownHours?.end ?? null, scheduleId: p.shift?.id ?? null, workCycleDays: p.cycle?.days ?? null,
    workCycleOnDays: p.cycle?.on ?? null, workCycleAnchor: p.cycle?.anchor ?? null, photoExempt: p.photoExempt, canFieldCheckIn: p.canFieldCheckIn,
    qrlessCheckInOverride: null, requireGeofenceOverride: null, canShareDevice: p.canShareDevice, isActive: p.isActive, activated: p.activated,
  }
}

const byName = (a, b) => a.fullName.localeCompare(b.fullName, 'az') || (a.id < b.id ? -1 : 1)
const fold = (s) => s.toLocaleLowerCase('az')

/** The filters of GET /api/admin/employees, in the server's words (AdminController). */
export function filterPeople({ active, left }, q) {
  const status = {
    activated: (p) => p.activated && !p.mustChangePin, pending: (p) => !p.activated, notstarted: (p) => !p.activated || p.mustChangePin,
    nopush: (p) => !p.pushEnabled, nodevice: (p) => !p.hasDevice,
  }[q.get('status') ?? '']
  const words = fold(q.get('search') ?? '').split(/\s+/).filter(Boolean)
  return (q.get('showLeft') === 'true' ? left : active)
    .filter((p) => !status || status(p))
    .filter((p) => !q.get('locationId') || p.locationId === q.get('locationId'))
    .filter((p) => !q.get('role') || p.role === q.get('role'))
    .filter((p) => words.every((w) => fold(`${p.fullName} ${p.fatherName} ${p.position} ${p.phoneNumber}`).includes(w)))
    .sort(byName)
}

/** One page. More than 200 rows are never handed out: the server answers a bigger ask with 25. */
export function page(rows, q) {
  const asked = Number(q.get('pageSize') ?? 25)
  const pageSize = asked >= 1 && asked <= 200 ? asked : 25
  const pageNo = Math.max(1, Number(q.get('page') ?? 1))
  return { slice: rows.slice((pageNo - 1) * pageSize, pageNo * pageSize), total: rows.length, page: pageNo, pageSize }
}

export function stats(active, left) {
  const activated = active.filter((p) => p.activated && !p.mustChangePin).length
  return {
    total: active.length, activated, notStarted: active.length - activated, noPush: active.filter((p) => !p.pushEnabled).length,
    noDevice: active.filter((p) => !p.hasDevice).length, leftCount: left.length,
  }
}

export const selectionRow = (p) => ({
  id: p.id, fullName: p.fullName, locationName: p.locationName, isActive: p.isActive, activated: p.activated, mustChangePin: p.mustChangePin,
  canShareDevice: p.canShareDevice, canFieldCheckIn: p.canFieldCheckIn,
})

/** «Vəzifələr» — the catalogue, plus one spelling that only exists on people's cards. */
export function positions(names, people) {
  const count = (name) => people.filter((p) => p.position === name).length
  return [
    ...names.map((name) => ({ id: guid(`position:${name}`), name, count: count(name), inCatalogue: true })),
    ...(people.length ? [{ id: null, name: 'Satıcı-məsləhətçi', count: 2, inCatalogue: false }] : []),
  ]
}

export function birthdays(people) {
  const month = TODAY.slice(5, 7)
  return people.filter((p) => p.birthDate?.slice(5, 7) === month).map((p) => {
    const day = Number(p.birthDate.slice(8))
    return {
      employeeId: p.id, fullName: p.fullName, locationName: p.locationName, birthDate: p.birthDate, day,
      turningAge: Number(TODAY.slice(0, 4)) - Number(p.birthDate.slice(0, 4)), isToday: p.birthDate.slice(5) === TODAY.slice(5),
    }
  }).sort((a, b) => a.day - b.day || a.fullName.localeCompare(b.fullName, 'az'))
}

// ── phones ───────────────────────────────────────────────────────────────────────────────────────────────────

const fingerprint = (name) => guid(`fp:${name}`).replaceAll('-', '')

/** «Bağlı telefonlar»: one or two contexts for everybody who has a phone. */
export function deviceBindings(people) {
  return people.filter((p) => p.hasDevice).flatMap((p) => {
    const rows = [[phoneOf(p), 'a']]
    if (randInt(`devices:${p.seat}`, 1, 2) === 2) rows.push(['iPhone · QRLog tətbiqi', 'b'])
    return rows.map(([deviceLabel, n]) => ({
      id: guid(`binding:${p.seat}:${n}`), employeeId: p.id, employeeName: p.fullName, deviceLabel: p.seat === '4:7' ? null : deviceLabel,
      deviceFingerprint: fingerprint(`${p.seat}:${n}`), boundVia: n === 'b' ? 'AutoBind' : pick(`via:${p.seat}`, ['Activation', 'Activation', 'AutoBind', 'AdminApproval']),
      boundAtUtc: minutesAgo(randInt(`bound:${p.seat}:${n}`, 900, 300_000)), lastSeenAtUtc: minutesAgo(randInt(`seen:${p.seat}:${n}`, 4, 4000)),
    }))
  }).sort((a, b) => (a.boundAtUtc < b.boundAtUtc ? 1 : -1))
}

/** Phones that carry several accounts — a brigade's shared handset, and one that nobody allowed. */
export function sharedDevices(people) {
  const bySeat = new Map(people.map((p) => [p.seat, p]))
  return [['Android · Chrome', ['3:3', '3:4', '3:14'], 21], ['Android · Samsung Internet', ['5:12', '5:13'], 95]].flatMap(([label, seats, ago], i) => {
    const holders = seats.map((s) => bySeat.get(s)).filter(Boolean)
    if (holders.length < 2) return []
    return [{
      fingerprint: fingerprint(`shared:${i}`), label, accountCount: holders.length, lastSeenAtUtc: minutesAgo(ago),
      employees: holders.map((p) => ({
        bindingId: guid(`sharedBinding:${p.seat}`), employeeId: p.id, fullName: p.fullName, position: p.position, canShareDevice: p.canShareDevice,
        boundAtUtc: minutesAgo(randInt(`sharedAt:${p.seat}`, 9000, 80_000)),
      })),
    }]
  })
}

export function deviceChanges(people) {
  const bySeat = new Map(people.map((p) => [p.seat, p]))
  return [['1:14', 38, 1, false], ['4:7', 190, 4, true], ['7:2', 1410, 0, false], ['0:12', 2900, 2, false]].flatMap(([seat, ago, recentNewDevices, autoBindLimitReached]) => {
    const p = bySeat.get(seat)
    return p ? [{
      requestId: guid(`change:${seat}`), employeeId: p.id, employeeName: p.fullName, currentDeviceFingerprint: seat === '7:2' ? null : fingerprint(`${seat}:a`),
      newDeviceFingerprint: fingerprint(`${seat}:new`), requestedAtUtc: minutesAgo(ago), recentNewDevices, autoBindLimitReached,
    }] : []
  })
}

export function pinResets(people) {
  const bySeat = new Map(people.map((p) => [p.seat, p]))
  return [['5:12', 12], ['2:11', 74], ['6:3', 1600]].flatMap(([seat, ago]) => {
    const p = bySeat.get(seat)
    return p ? [{ requestId: guid(`pin:${seat}`), employeeId: p.id, employeeName: p.fullName, phoneNumber: p.phoneNumber, email: null, requestedAtUtc: minutesAgo(ago) }] : []
  })
}
