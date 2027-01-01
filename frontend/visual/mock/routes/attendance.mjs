import { addDays, TODAY } from '../clock.mjs'
import * as notices from '../data/notices.mjs'
import { problems } from '../data/problems.mjs'
import * as reports from '../data/reports.mjs'
import { minutesAgo } from '../clock.mjs'
import * as requests from '../data/requests.mjs'
import { birthdays } from '../data/roster.mjs'
import { adminOnly, notFound, reply, workbook } from '../http.mjs'

/** The board, the reports and the records behind them. */

const PHOTO = 'http://localhost:5103/mock-photo'

/** The people a report covers: the caller's branches, or the one picked in the filter. */
const scope = (w, query) => {
  const id = query.get('locationId')
  return id ? w.visible.filter((p) => p.locationId === id) : w.visible
}
const scopeLabel = (w, query) => w.locationName(query.get('locationId')) ?? (w.role === 'admin' ? 'Bütün filiallar' : w.branches.map((b) => b.name).join(', '))
const range = (query) => [query.get('from') ?? `${TODAY.slice(0, 8)}01`, query.get('to') ?? TODAY]
const report = (make) => (w, { query }) => make(w.attendance, scope(w, query), ...range(query), scopeLabel(w, query))
const problemsOf = (w, from, to) => problems(w.visible, w.branches, from, to)

/** Who and which day a record belongs to. Ids are handed out by the engine as rows are read. */
const owner = (w, recordId) => w.attendance.recordOwner.get(recordId)

function photos(w, recordId, exit) {
  const o = owner(w, recordId)
  if (!o) return notFound('RecordNotFound')
  const r = w.attendance.boardRow(o.person, o.day)
  const has = exit ? r.hasCheckOutPhoto : r.hasPhoto
  const face = exit ? { faceMatchScore: r.checkOutFaceMatchScore, faceMatchStatus: r.checkOutFaceMatchStatus ?? 'NotChecked' } : { faceMatchScore: r.faceMatchScore, faceMatchStatus: r.faceMatchStatus }
  // A mismatch shows two different heads; a match shows the same one twice.
  const shown = has ? `${PHOTO}/${encodeURIComponent(face.faceMatchStatus === 'Mismatch' ? `${o.person.seat}-basqa` : o.person.seat)}.svg` : null
  const reference = face.faceMatchStatus === 'NoReference' ? null : `${PHOTO}/${encodeURIComponent(o.person.seat)}.svg`
  return exit
    ? { hasPhoto: has, checkOutPhotoUrl: shown, checkOutPhotoTakenAtUtc: has ? r.checkOutAtUtc : null, referencePhotoUrl: reference, ...face }
    : { hasPhoto: has, checkInPhotoUrl: shown, checkInPhotoTakenAtUtc: has ? r.checkInAtUtc : null, referencePhotoUrl: reference, ...face }
}

const recordAnswer = (w, recordId, body) => {
  const o = owner(w, recordId)
  const f = o && w.attendance.dayOf(o.person, o.day)
  return { recordId, employeeId: o?.person.id ?? w.me.id, attendanceDate: o?.day ?? TODAY, checkInAtUtc: body?.checkInAtUtc ?? f?.inUtc ?? null, checkOutAtUtc: body?.checkOutAtUtc ?? f?.outUtc ?? null, status: 'OnTime' }
}

const badges = (w) => ({
  deviceChanges: w.deviceChanges.length, pinResets: w.pinResets.length, openRecords: requests.openRecords(w.attendance, w.visible).length,
  overdueTasks: w.tasks.filter((t) => !t.isDone && t.dueDate && t.dueDate < TODAY).length,
  suspiciousToday: w.visible.map((p) => w.attendance.boardRow(p, TODAY)).filter((r) => r.faceMatchStatus === 'Mismatch' || r.checkInMockLocation).length,
})

export const attendanceRoutes = {
  'GET /api/reports/today': (w, { query }) => w.visible.map((p) => w.attendance.boardRow(p, query.get('date') ?? TODAY)).sort((a, b) => a.employeeName.localeCompare(b.employeeName, 'az')),
  'GET /api/reports/day-templates': () => [],
  'POST /api/reports/export-day': workbook,
  'GET /api/reports/my-locations': (w) => w.branches.map(({ id, name }) => ({ id, name })),
  'GET /api/reports/dashboard': report(reports.dashboard),
  'GET /api/reports/summary': report(reports.summary),
  'GET /api/reports/summary/export': workbook,
  'GET /api/reports/my-summary': (w, { query }) => reports.summary(w.attendance, w.active.filter((p) => p.id === w.me.id), ...range(query), w.me.fullName),
  'GET /api/reports/employee-days': (w, { query }) => (w.person(query.get('employeeId')) && w.active.length ? reports.employeeDays(w.attendance, w.person(query.get('employeeId')), ...range(query)) : []),
  'GET /api/reports/hr-stats': report(reports.hrStats),
  'GET /api/reports/payroll': report(reports.payroll),
  'GET /api/reports/payroll/export': adminOnly(workbook),
  'GET /api/reports/tabel': (w, { query }) => reports.tabel(w.attendance, scope(w, query), Number(query.get('year')), Number(query.get('month')), scopeLabel(w, query)),
  'GET /api/reports/tabel/export': workbook,
  'GET /api/reports/problems': (w, { query }) => problemsOf(w, ...range(query)),
  'GET /api/reports/geofence-fit': (w, { query }) => reports.geofenceFit(w.locations, Number(query.get('days') ?? 40)),
  'GET /api/reports/shift-mismatch': (w, { query }) => reports.shiftMismatch(w.visible, Number(query.get('days') ?? 21)),
  'GET /api/reports/stuck-devices': (w) => reports.stuckDevices(w.visible, minutesAgo),

  'GET /api/attendance/employee/:id': (w, { params }) => (w.person(params.id) ? reports.records(w.attendance, w.person(params.id), addDays(TODAY, -60), TODAY) : notFound('EmployeeNotFound')),
  'GET /api/attendance/:id/photo-url': (w, { params }) => photos(w, params.id, false),
  'GET /api/attendance/:id/checkout-photo-url': (w, { params }) => photos(w, params.id, true),

  // ── «Düzəliş» — the administrator's corrections ──
  'GET /api/admin/attendance/open': (w) => requests.openRecords(w.attendance, w.visible),
  'POST /api/admin/attendance/close-open': (_, { body }) => ({ closed: body?.recordIds?.length ?? 0, skipped: 0, awaiting: 0, flexible: 0 }),
  'POST /api/admin/attendance/recompute': adminOnly((w, { query }) => ({ days: 28, employees: w.active.length, from: query.get('from'), to: query.get('to') })),
  'POST /api/admin/attendance/recheck-faces': adminOnly(() => ({ queued: 312 })),
  'GET /api/admin/attendance/self-corrections': (w) => w.corrections,
  'PUT /api/admin/attendance/self-corrections/setting': adminOnly((w, { body }) => { w.corrections.needsApproval = body.needsApproval; return { needsApproval: body.needsApproval } }),
  'POST /api/admin/attendance/self-corrections/:id/decide': (w, { params, body }) => {
    const item = w.corrections.items.find((i) => i.id === params.id)
    if (item) Object.assign(item, { awaitsApproval: false, mayDecide: false, decision: { approved: body.approve, reason: body.reason, byName: w.me.fullName, atUtc: minutesAgo(0) } })
    return { status: body.approve ? 'Approved' : 'Rejected' }
  },
  'POST /api/admin/attendance': (w, { body }) => ({ ...recordAnswer(w, 'yeni', body), employeeId: body?.employeeId, attendanceDate: body?.date }),
  'PUT /api/admin/attendance/:id': (w, { params, body }) => recordAnswer(w, params.id, body),
  'DELETE /api/admin/attendance/:id': (_, { params }) => ({ deleted: params.id }),
  'POST /api/admin/attendance/:id/clear-checkout': (w, { params }) => ({ ...recordAnswer(w, params.id), checkOutAtUtc: null, status: 'Incomplete' }),
  'POST /api/admin/attendance/:id/void-fraud': (_, { params }) => ({ voided: params.id, devicesRevoked: 0, notified: 1 }),
  'POST /api/admin/attendance/:id/unvoid': (_, { params }) => ({ unvoided: params.id }),
  'POST /api/admin/attendance/:id/send-photo-warning': () => ({ sent: true, notified: 1 }),
  'GET /api/admin/missed-checkout/pending': (w) => w.missed,
  'POST /api/admin/missed-checkout/:id/approve': (w, { params }) => { w.missed = w.missed.filter((m) => m.id !== params.id); return { status: 'Approved' } },
  'POST /api/admin/missed-checkout/:id/reject': (w, { params }) => { w.missed = w.missed.filter((m) => m.id !== params.id); return { status: 'Rejected' } },

  // ── the bell and the notification centre ──
  'GET /api/admin/notifications': adminOnly((w) => notices.bell({
    attendance: w.attendance, people: w.visible, deviceChanges: w.deviceChanges, pinResets: w.pinResets, openRecords: requests.openRecords(w.attendance, w.visible),
    problemsToday: problemsOf(w, TODAY, TODAY).rejectedCount, birthdays: birthdays(w.visible),
  })),
  'GET /api/admin/notifications/badges': adminOnly(badges),
  'GET /api/notifications': (w, { query }) => {
    const limit = Number(query.get('limit') ?? 30)
    const from = Number(query.get('cursor') ?? 0)
    const rows = w.notes.filter((n) => (!query.get('type') || n.typeKey === query.get('type')) && (!query.get('locationId') || n.locationId === query.get('locationId')) && (query.get('unread') !== 'true' || !n.readAtUtc))
    return { items: rows.slice(from, from + limit), nextCursor: rows.length > from + limit ? String(from + limit) : null }
  },
  'GET /api/notifications/unread-count': (w) => ({ unread: w.notes.filter((n) => !n.readAtUtc).length, more: false }),
  'POST /api/notifications/:id/read': (w, { params }) => { const n = w.notes.find((x) => x.id === params.id); if (n) n.readAtUtc = minutesAgo(0); return { id: params.id, readAtUtc: minutesAgo(0) } },
  'POST /api/notifications/read-all': (w) => { const open = w.notes.filter((n) => !n.readAtUtc); for (const n of open) n.readAtUtc = minutesAgo(0); return { marked: open.length } },
  // No ticket, so the page never opens the live connection (a refusal the page is written to live with).
  'POST /api/notifications/stream-ticket': () => reply(403, null),
  'GET /api/notifications/preferences': (w) => (w.preferences ??= notices.preferences(
    w.branches.map((b) => ({ id: b.id, name: b.name, structureId: w.structureIdOf(b.id), structureName: w.structureName(b.id) })), w.role === 'admin',
  )),
  'PUT /api/notifications/preferences': (w, { body }) => {
    const p = attendanceRoutes['GET /api/notifications/preferences'](w)
    for (const t of p.types) t.enabled = body.enabledTypes.includes(t.key)
    return Object.assign(p, { branchMode: body.branchMode, locationIds: body.locationIds, channels: { inApp: body.inApp, push: body.push, web: body.web }, updatedAtUtc: minutesAgo(0) })
  },
}
