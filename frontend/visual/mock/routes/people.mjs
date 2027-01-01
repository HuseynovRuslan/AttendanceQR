import { minutesAgo, TODAY } from '../clock.mjs'
import { overridesOf } from '../data/plan.mjs'
import { POSITIONS } from '../data/company.mjs'
import { guid, randInt } from '../data/random.mjs'
import * as roster from '../data/roster.mjs'
import { adminOnly, managerOnly, notFound, reply, workbook } from '../http.mjs'

/** Staff, their phones, PINs, shifts and leaves. */

const PIN = '0000'
const row = (w) => (p) => roster.listRow(p, w.locationName)
const known = (w, id, make) => { const p = w.person(id); return p ? make(p) : notFound('EmployeeNotFound') }
const done = (list, id) => { const i = list.findIndex((r) => (r.requestId ?? r.id) === id); if (i >= 0) list.splice(i, 1) }
const managerPeople = (w, includeSelf) => w.visible.concat(w.left.filter((p) => w.branches.some((b) => b.id === p.locationId))).filter((p) => includeSelf || p.id !== w.me.id)
const invited = (id) => ({ employeeId: id, tempPin: PIN, activationToken: null, activationUrl: null })
const changed = (_, { body }) => ({ changed: body?.employeeIds?.length ?? 0, total: body?.employeeIds?.length ?? 0, skipped: 0 })

/** What the server says after leaves are filed for several people at once. */
function fileLeaves(w, { body }) {
  const people = (body?.employeeIds ?? [body?.employeeId]).map((id) => w.person(id)).filter(Boolean)
  for (const p of people) w.addLeave(p, body.type, body.fromDate, body.toDate, body.note ?? null, guid(`filed:${p.id}:${body.fromDate}:${w.leaves.length}`))
  return { created: people.map((p) => ({ employeeId: p.id, fullName: p.fullName })), skipped: [] }
}
const leaveList = (w, { query }) => w.leaves
  .filter((l) => w.visible.some((p) => p.id === l.employeeId) || w.left.some((p) => p.id === l.employeeId))
  .filter((l) => (!query.get('from') || l.toDate >= query.get('from')) && (!query.get('to') || l.fromDate <= query.get('to')) && (!query.get('employeeId') || l.employeeId === query.get('employeeId')))
const dropLeave = (w, { params }) => (w.removeLeave(params.id) ? { deleted: params.id } : notFound('LeaveNotFound'))

const schedule = ({ key: _, ...s }) => s
const saveSchedule = (w, { params, body }) => ({
  id: params.id ?? guid(`shift:${body?.name}`), locationName: w.locationName(body?.locationId), isOvernight: body?.shiftEnd <= body?.shiftStart, dayHours: {}, ...body,
})

/** «Mövcudluq yoxlaması» on the profile: somebody is asked now and then whether they are still at the site. */
const presence = (w, { params }) => known(w, params.id, (p) => {
  const on = p.branch === 5
  const checks = on ? [['Inside', 95, 38], ['Inside', 1520, 61], ['NoAnswer', 1700, null], ['Outside', 2960, 780], ['GpsFailed', 4400, null]] : []
  return {
    on, branchName: p.locationName, branchEveryHours: on ? 3 : null, untilUtc: on ? minutesAgo(-12960) : null, setAtUtc: on ? minutesAgo(7200) : null, setByName: on ? 'Tural Həsənli' : null, canChange: w.role !== 'restricted', allowedDays: [1, 7, 14, 30],
    week: { asked: checks.length, inside: on ? 2 : 0, outside: on ? 1 : 0, noAnswer: on ? 1 : 0, gpsFailed: on ? 1 : 0, late: 0 },
    checks: checks.map(([result, ago, distanceMeters], i) => ({
      id: guid(`check:${p.seat}:${i}`), sentAtUtc: minutesAgo(ago), result, respondedAtUtc: result === 'NoAnswer' ? null : minutesAgo(ago - 3), late: false, distanceMeters,
      radiusMeters: 300, accuracyMeters: distanceMeters ? randInt(`checkAcc:${i}`, 6, 30) : null, reached: 1, branch: p.locationName,
    })),
  }
})

export const peopleRoutes = {
  'GET /api/admin/employees': adminOnly((w, { query }) => {
    const { slice, total, page, pageSize } = roster.page(roster.filterPeople(w, query), query)
    return { items: slice.map(row(w)), total, page, pageSize }
  }),
  'GET /api/admin/employees/stats': adminOnly((w, { query }) => {
    const here = (p) => !query.get('locationId') || p.locationId === query.get('locationId')
    return roster.stats(w.active.filter(here), w.left.filter(here))
  }),
  'GET /api/admin/employees/selection': adminOnly((w, { query }) => roster.filterPeople(w, query).map(roster.selectionRow)),
  'GET /api/admin/employees/xlsx-template': adminOnly(workbook),
  'GET /api/admin/employees/:id': adminOnly((w, { params }) => known(w, params.id, (p) => roster.fullCard(p, w.locationName))),
  'GET /api/admin/employees/:id/presence-checks': presence,
  'PUT /api/admin/employees/:id/presence-checks': presence,
  'POST /api/admin/employees/invite': adminOnly((_, { body }) => invited(guid(`new:${body?.fullName}`))),
  'PUT /api/admin/employees/:id': adminOnly((_, { params }) => ({ id: params.id })),
  'DELETE /api/admin/employees/:id': adminOnly((_, { params }) => ({ deleted: params.id, forced: false })),
  'POST /api/admin/employees/:id/reinvite': adminOnly((_, { params }) => invited(params.id)),
  'POST /api/admin/employees/:id/reset-pin': adminOnly(() => ({ tempPin: PIN })),
  'POST /api/admin/employees/:id/reset-attendance': adminOnly(() => ({ attendanceRecordsDeleted: 21, summariesDeleted: 28 })),
  'POST /api/admin/employees/:id/reset-reference-photo': adminOnly((_, { params }) => ({ id: params.id })),
  'POST /api/admin/employees/reset-all-reference-photos': adminOnly((w) => ({ reset: w.active.length })),
  'POST /api/admin/employees/bulk-reset-pin': adminOnly((w, { body }) => ({
    issued: (body?.employeeIds ?? []).map((id) => w.person(id)).filter(Boolean).map((p) => ({ id: p.id, fullName: p.fullName, phoneNumber: p.phoneNumber, tempPin: PIN })), skipped: [],
  })),
  'POST /api/admin/employees/bulk-permission/:what': adminOnly(changed),
  'POST /api/admin/employees/bulk-schedule': adminOnly(changed),
  'POST /api/admin/employees/bulk-invite': adminOnly((_, { body }) => ({
    createdCount: body.rows.length, failedCount: 0, failed: [],
    created: body.rows.map((r) => ({ employeeId: guid(`new:${r.fullName}`), fullName: r.fullName, phoneNumber: r.phoneNumber ?? null, activationToken: 'numune', activationUrl: 'http://localhost:5317/activate?token=numune' })),
  })),
  // As on the server: a line with neither a phone nor an e-mail comes back as failed, the others go through.
  'POST /api/admin/employees/bulk-import': adminOnly((_, { body }) => {
    const isGood = (r) => r.phoneNumber || r.email
    const created = body.rows.filter(isGood).map((r) => ({ employeeId: guid(`new:${r.fullName}`), fullName: r.fullName, phoneNumber: r.phoneNumber ?? null, tempPin: PIN }))
    const failed = body.rows.filter((r) => !isGood(r)).map((r) => ({ fullName: r.fullName, error: 'NeedEmailOrPhone' }))
    return { createdCount: created.length, failedCount: failed.length, created, failed }
  }),
  'POST /api/admin/employees/parse-xlsx': adminOnly(() => ({ rows: [] })),

  'GET /api/admin/positions': adminOnly((w) => roster.positions(w.scenario === 'empty' ? [] : POSITIONS, w.active)),
  'POST /api/admin/positions': adminOnly((_, { body }) => ({ id: guid(`position:${body?.name}`), name: body?.name, count: 0, inCatalogue: true })),
  'POST /api/admin/positions/adopt': adminOnly((_, { body }) => ({ id: guid(`position:${body?.name}`), name: body?.name })),
  'POST /api/admin/positions/merge': adminOnly((_, { body }) => ({ movedEmployees: 2, into: body?.into })),
  'PUT /api/admin/positions/:id': adminOnly((_, { body }) => ({ name: body?.name, merged: false, movedEmployees: 0 })),
  'DELETE /api/admin/positions/:id': adminOnly((_, { params }) => ({ deleted: params.id })),
  'GET /api/admin/birthdays': (w) => roster.birthdays(w.visible),

  // ── the branch manager's twins ──
  'GET /api/manager/locations': managerOnly((w) => w.branches.map(({ id, name }) => ({ id, name }))),
  'GET /api/manager/employee-branches': managerOnly((w) => w.branches.map(({ id, name }) => ({ id, name, canCreate: true, canMove: true }))),
  'GET /api/manager/positions': managerOnly(() => POSITIONS.map((name) => ({ name }))),
  'GET /api/manager/employees': managerOnly((w, { query }) => managerPeople(w, query.get('includeSelf') === 'true').map((p) => roster.managerCard(p, w.me))),
  'GET /api/manager/employees/:id': managerOnly((w, { params }) => known(w, params.id, (p) => roster.managerCard(p, w.me))),
  'POST /api/manager/employees': managerOnly((_, { body }) => ({ id: guid(`new:${body?.fullName}`), tempPin: PIN })),
  'PUT /api/manager/employees/:id': managerOnly((_, { params }) => ({ id: params.id })),
  'POST /api/manager/employees/:id/reset-pin': managerOnly((_, { params }) => ({ id: params.id, tempPin: PIN })),
  'PUT /api/manager/employees/:id/phone': managerOnly((_, { params }) => ({ id: params.id })),
  'POST /api/manager/employees/bulk-permission/:what': managerOnly(changed),
  'GET /api/manager/credential-targets': managerOnly((w, { query }) => roster.filterPeople(w, new URLSearchParams({ search: query.get('q') ?? '' })).slice(0, 10).map((p) => ({
    id: p.id, fullName: p.fullName, position: p.position, locationName: p.locationName, isManager: p.role === 'Manager', phoneTail: p.phoneNumber.slice(-2), activated: p.activated,
  }))),
  'GET /api/manager/leave-subjects': managerOnly((w) => w.visible.map((p) => ({ id: p.id, fullName: p.fullName, position: p.position, locationName: p.locationName, isSelf: p.id === w.me.id, isColleague: p.role === 'Manager' && p.id !== w.me.id }))),
  'GET /api/manager/leaves': managerOnly((w, req) => leaveList(w, req).map(({ createdAtUtc: _a, createdBy: _b, ...l }) => l)),
  'POST /api/manager/leaves': managerOnly(fileLeaves),
  'DELETE /api/manager/leaves/:id': managerOnly(dropLeave),
  'GET /api/manager/schedules': managerOnly((w) => w.schedules.filter((s) => !s.locationId || w.branches.some((b) => b.id === s.locationId)).map(schedule)),
  'POST /api/manager/schedules': managerOnly((_, { body }) => ({ id: guid(`shift:${body?.name}`) })),
  'PUT /api/manager/schedules/:id': managerOnly((_, { params }) => ({ id: params.id })),
  'DELETE /api/manager/schedules/:id': managerOnly((_, { params }) => ({ deleted: params.id })),

  // ── leaves, shifts ──
  'GET /api/admin/leaves': adminOnly((w, req) => leaveList(w, req).map(({ createdBy: _, ...l }) => l)),
  'POST /api/admin/leaves': adminOnly(fileLeaves),
  'DELETE /api/admin/leaves/:id': adminOnly(dropLeave),
  'GET /api/admin/schedules': (w) => w.schedules.map(schedule),
  'POST /api/admin/schedules': adminOnly(saveSchedule),
  'PUT /api/admin/schedules/:id': adminOnly(saveSchedule),
  'DELETE /api/admin/schedules/:id': adminOnly((_, { params }) => ({ deleted: params.id })),
  'GET /api/admin/shift-overrides/employee/:id': (w, { params }) => known(w, params.id, (p) => overridesOf(w, p)),
  'POST /api/admin/shift-overrides': () => ({ ok: true }),
  'DELETE /api/admin/shift-overrides/:id': () => ({ ok: true }),

  // ── phones and PINs ──
  'GET /api/admin/device-change/pending': (w) => w.deviceChanges,
  'POST /api/admin/device-change/:id/approve': (w, { params }) => { done(w.deviceChanges, params.id); return { status: 'Approved' } },
  'POST /api/admin/device-change/:id/reject': (w, { params }) => { done(w.deviceChanges, params.id); return { status: 'Rejected' } },
  'GET /api/admin/pin-resets': (w) => w.pinResets,
  'POST /api/admin/pin-resets/:id/resolve': (w, { params }) => { done(w.pinResets, params.id); return { tempPin: PIN } },
  'POST /api/admin/pin-resets/:id/dismiss': (w, { params }) => { done(w.pinResets, params.id); return { status: 'Dismissed' } },
  'GET /api/admin/device-bindings': (w) => w.bindings,
  'GET /api/admin/device-bindings/shared': (w) => roster.sharedDevices(w.visible),
  'POST /api/admin/device-bindings/device/revoke-all': () => ({ revoked: 3 }),
  'POST /api/admin/device-bindings/:id/revoke': (w, { params }) => { done(w.bindings, params.id); return { status: 'Revoked' } },

  // ── the board's two hand-written answers ──
  'POST /api/admin/absence-marks': (w, { body }) => { w.attendance.absenceMarks.set(`${body.employeeId}|${body.date}`, w.me.fullName); w.attendance.cache.clear(); return { ok: true } },
  'DELETE /api/admin/absence-marks': (w, { query }) => {
    if (query.get('date') > TODAY) return reply(400, { error: 'FutureDate' })
    w.attendance.absenceMarks.set(`${query.get('employeeId')}|${query.get('date')}`, null)
    w.attendance.cache.clear()
    return { ok: true }
  },
}
