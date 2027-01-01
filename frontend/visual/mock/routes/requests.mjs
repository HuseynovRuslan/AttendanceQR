import { minutesAgo, TODAY } from '../clock.mjs'
import { fieldVisits, visitChecklist } from '../data/requests.mjs'
import { guid } from '../data/random.mjs'
import { adminOnly, notFound, reply } from '../http.mjs'

/** Hours off, site visits, field visits, tasks and the change-request centre. */

const PHOTO = 'http://localhost:5103/mock-photo'
const find = (list, id, error) => list.find((r) => r.id === id) ?? { __missing: error }
const change = (list, id, error, fields) => { const r = find(list, id, error); return r.__missing ? notFound(error) : Object.assign(r, fields) }

const decideHourly = (status) => (w, { params, body }) => change(w.hourly, params.id, 'NotFound', {
  status, decidedByName: w.me.fullName, decidedAtUtc: minutesAgo(0), decisionNote: body?.note ?? null, ...(body?.isPaid === undefined ? {} : { isPaid: body.isPaid }),
})

const board = (w, day) => ((w.visits ??= {})[day] ??= fieldVisits(w.visible, w.attendance, day, w.admin.fullName))
const visit = (w, id) => Object.values(w.visits ?? {}).flat().find((v) => v.id === id) ?? board(w, TODAY).find((v) => v.id === id)
const setVisit = (w, id, fields) => { const v = visit(w, id); return v ? Object.assign(v, fields) : notFound('VisitNotFound') }

const task = (w, id) => w.tasks.find((t) => t.id === id)
const setTask = (w, id, fields) => { const t = task(w, id); return t ? Object.assign(t, fields) : notFound('TaskNotFound') }

const REVIEW = new Set(['NeedsReview'])
const STATUS = { verified: 'Verified', pending: 'Pending', review: 'NeedsReview', approved: 'Approved', rejected: 'Rejected' }

const decideRequest = (status) => (w, { params, body }) => {
  const d = w.approvals.find((r) => r.request.id === params.id)
  if (!d) return notFound('RequestNotFound')
  Object.assign(d.request, { status, decidedBy: w.me.fullName, decidedAtUtc: minutesAgo(0), decisionNote: body?.note ?? null, canDecide: false, canCancel: false, waitingOver24h: false })
  d.history.push({ kind: status, atUtc: minutesAgo(0), actor: w.me.fullName, note: body?.note ?? null, data: null })
  const { id, number, locationName, subject, createdAtUtc } = d.request
  return { request: { id, number, status, locationName, subject, createdAtUtc, replayed: false }, ...(status === 'Approved' ? { employeeId: guid(`approved:${id}`), tempPin: '0000' } : {}) }
}

export const requestRoutes = {
  'GET /api/admin/hourly-leaves': (w, { query }) => {
    const q = (query.get('q') ?? '').toLocaleLowerCase('az')
    const status = query.get('status')
    return w.hourly.filter((h) => (!status || status === 'all' || h.status === status) && (!query.get('from') || h.date >= query.get('from')) && (!query.get('to') || h.date <= query.get('to'))
      && (!query.get('locationId') || h.locationName === w.locationName(query.get('locationId'))) && (!query.get('paid') || String(h.isPaid) === query.get('paid')) && h.employeeName.toLocaleLowerCase('az').includes(q))
  },
  'GET /api/admin/hourly-leaves/pending-count': (w) => ({ count: w.hourly.filter((h) => h.status === 'Pending').length }),
  'GET /api/admin/hourly-leaves/summary': (w) => {
    const today = w.hourly.filter((h) => h.status === 'Approved' && h.date === TODAY)
    return { date: TODAY, pending: w.hourly.filter((h) => h.status === 'Pending').length, approvedToday: today.length, todayCount: today.length, todayMinutes: today.reduce((n, h) => n + h.minutes, 0) }
  },
  'POST /api/admin/hourly-leaves': (w, { body }) => {
    const p = w.person(body.employeeId)
    const [a, b] = [body.from, body.to].map((t) => Number(t.slice(0, 2)) * 60 + Number(t.slice(3)))
    const row = {
      id: guid(`hourly:new:${w.hourly.length}`), employeeId: p.id, employeeName: p.fullName, locationName: p.locationName, date: body.date, from: body.from, to: body.to, minutes: b - a, isPaid: body.isPaid,
      reason: body.reason, status: 'Approved', createdAtUtc: minutesAgo(0), requestedByName: w.me.fullName, decidedByName: w.me.fullName, decidedAtUtc: minutesAgo(0), decisionNote: null, own: false,
    }
    w.hourly.unshift(row)
    return row
  },
  'POST /api/admin/hourly-leaves/:id/approve': decideHourly('Approved'),
  'POST /api/admin/hourly-leaves/:id/reject': decideHourly('Rejected'),
  'POST /api/admin/hourly-leaves/:id/revoke': decideHourly('Revoked'),

  'GET /api/admin/site-visits': (w, { query }) => {
    const [from, to] = [query.get('from') ?? '2026-12-01', query.get('to') ?? TODAY]
    const status = STATUS[query.get('status')]
    const items = w.sites.filter((v) => v.visitedAtUtc.slice(0, 10) >= from && v.visitedAtUtc.slice(0, 10) <= to && (!status || v.status === status) && (!query.get('employeeId') || v.employeeId === query.get('employeeId'))
      && (!query.get('locationId') || v.locationName === w.locationName(query.get('locationId'))) && (!query.get('structureId') || v.structureName === w.structures.find((s) => s.id === query.get('structureId'))?.name))
    return { items, truncated: false, from, to }
  },
  'GET /api/admin/site-visits/review-count': (w) => ({ count: w.sites.filter((v) => REVIEW.has(v.status)).length }),
  'GET /api/admin/site-visits/:id/photo': (w, { params }) => {
    const v = w.sites.find((s) => s.id === params.id)
    if (!v?.photoAvailable) return reply(404, { error: 'PhotoNotFound' })
    return { visitPhotoUrl: `${PHOTO}/${v.faceStatus === 'Mismatch' ? `basqa-${v.employeeId}` : v.employeeId}.svg`, referencePhotoUrl: v.faceStatus === 'NoReference' ? null : `${PHOTO}/${v.employeeId}.svg` }
  },
  'POST /api/admin/site-visits/:id/review': (w, { params, body }) => change(w.sites, params.id, 'NotFound', {
    status: body.approve ? 'Approved' : 'Rejected', review: body.approve ? 'Approved' : 'Rejected', reviewedByName: w.me.fullName, reviewedAtUtc: minutesAgo(0), reviewNote: body.note ?? null,
  }),

  'GET /api/field-visits': (w, { query }) => board(w, query.get('date') ?? TODAY),
  'POST /api/field-visits': (_, { body }) => ({ id: guid(`visit:new:${body?.employeeId}`) }),
  'GET /api/field-visits/assignable': (w) => w.visible.filter((p) => p.canFieldCheckIn).map((p) => ({ id: p.id, fullName: p.fullName, location: p.locationName })),
  'GET /api/field-visits/sites': (w) => ({ sites: w.branches.slice(0, 5).map((b, i) => ({ id: b.id, name: b.name, distanceMeters: 90 + i * 640 })), recent: [] }),
  'GET /api/field-visits/mine': () => [],
  'GET /api/field-visits/:id/checklist': (w, { params }) => visitChecklist(visit(w, params.id)),
  'GET /api/field-visits/:id/work-photo': (w, { params }) => { const v = visit(w, params.id); return v?.hasWorkPhoto ? { url: `${PHOTO}/is-${v.id}.svg`, takenAtUtc: v.checkOutAtUtc } : { url: null, takenAtUtc: null } },
  'POST /api/field-visits/:id/review': (w, { params, body }) => setVisit(w, params.id, { reviewOk: body.ok, reviewNote: body.note, reviewedAtUtc: minutesAgo(0) }),
  'POST /api/field-visits/:id/cancel': (w, { params }) => setVisit(w, params.id, { status: 'Cancelled' }),
  'POST /api/field-visits/:id/force-checkout': (w, { params, body }) => setVisit(w, params.id, { status: 'Completed', checkOutAtUtc: body?.atUtc ?? minutesAgo(0) }),
  'POST /api/field-visits/:id/discard': (w, { params }) => { const v = visit(w, params.id); if (v) v.status = 'Cancelled'; return { id: params.id, status: 'Cancelled', minutes: null } },

  'GET /api/tasks/access': (w) => ({ canAccess: w.role === 'admin' || w.role === 'manager' }),
  'GET /api/tasks/assignable': (w) => w.active.filter((p) => p.role !== 'Employee').map((p) => ({ id: p.id, name: p.fullName })),
  'GET /api/tasks': (w) => w.tasks,
  'POST /api/tasks': (w, { body }) => {
    const row = { id: guid(`task:${body.title}:${w.tasks.length}`), title: body.title, isDone: false, isImportant: false, dueDate: null, by: w.me.fullName, at: minutesAgo(0), assignedToEmployeeId: null, assignedToName: null }
    w.tasks.unshift(row)
    return { id: row.id, by: row.by }
  },
  'POST /api/tasks/:id/toggle': (w, { params }) => setTask(w, params.id, { isDone: !task(w, params.id)?.isDone }),
  'POST /api/tasks/:id/important': (w, { params }) => setTask(w, params.id, { isImportant: !task(w, params.id)?.isImportant }),
  'PUT /api/tasks/reorder': () => ({ ok: true }),
  'PUT /api/tasks/:id/title': (w, { params, body }) => setTask(w, params.id, { title: body.title }),
  'PUT /api/tasks/:id/due': (w, { params, body }) => setTask(w, params.id, { dueDate: body.dueDate }),
  'PUT /api/tasks/:id/assign': (w, { params, body }) => setTask(w, params.id, { assignedToEmployeeId: body.employeeId, assignedToName: w.person(body.employeeId)?.fullName ?? null }),
  'DELETE /api/tasks/:id': (w, { params }) => { w.tasks = w.tasks.filter((t) => t.id !== params.id); return { removed: true } },

  // The admin decides, the manager asks as a timekeeper, the restricted one only looks.
  'GET /api/approvals/me': (w) => (w.role === 'employee' ? { enabled: false } : {
    enabled: true, queueCount: w.approvals.filter((a) => a.request.canDecide).length,
    // The branches outside any structure work the old way: no requests there.
    branches: w.branches.map((b) => { const s = w.structureIdOf(b.id); return { locationId: b.id, name: b.name, structureId: s, structureName: w.structureName(b.id), canRequest: !!s && w.role !== 'restricted', canActDirectly: w.role === 'admin', isApprover: !!s && w.role === 'admin', standsIn: false, canView: true } }),
  }),
  'GET /api/approvals/requests': (w, { query }) => {
    const view = query.get('view')
    const items = w.approvals.map((a) => a.request).filter((r) => (view === 'queue' ? r.canDecide : view === 'mine' ? r.requestedByMe : true))
      .filter((r) => (!query.get('status') || r.status === query.get('status')) && (!query.get('locationId') || r.locationId === query.get('locationId')))
    return { items: items.slice(0, Number(query.get('limit') ?? 200)) }
  },
  'GET /api/approvals/requests/:id': (w, { params }) => w.approvals.find((a) => a.request.id === params.id) ?? notFound('RequestNotFound'),
  'GET /api/approvals/options': (w, { query }) => ({
    positions: ['Anbardar', 'Fəhlə', 'Mühafizəçi', 'Satış məsləhətçisi', 'Sürücü', 'Təmizlik işçisi'],
    schedules: w.schedules.filter((s) => !s.locationId || s.locationId === query.get('locationId')).map((s) => ({ id: s.id, name: s.name, start: s.shiftStart, end: s.shiftEnd, branchOnly: !!s.locationId })),
  }),
  'POST /api/approvals/requests/employee-create': (w, { body }) => ({ id: guid(`request:new:${body.lastName}`), number: 49, status: 'Pending', locationName: w.locationName(body.locationId), subject: `${body.firstName} ${body.lastName}`, createdAtUtc: minutesAgo(0), replayed: false }),
  'POST /api/approvals/requests/:id/approve': adminOnly(decideRequest('Approved')),
  'POST /api/approvals/requests/:id/reject': adminOnly(decideRequest('Rejected')),
  'POST /api/approvals/requests/:id/cancel': decideRequest('Cancelled'),
}
