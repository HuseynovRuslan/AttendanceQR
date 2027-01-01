import { TODAY } from '../clock.mjs'
import * as access from '../data/access.mjs'
import { BRANDING, GROUP_COMPANIES } from '../data/company.mjs'
import * as notices from '../data/notices.mjs'
import { planChanges, planGrid } from '../data/plan.mjs'
import { guid } from '../data/random.mjs'
import { adminOnly, notFound, raw, reply } from '../http.mjs'

/** The company itself: branches, shifts on the calendar, rights, structures, announcements, equipment, the bill. */

const location = ({ people: _, ...l }) => l
const branch = (w, id) => [...w.locations, w.closedBranch].find((l) => l.id === id)
const saveBranch = (w, { params, body }) => ({ ...location(branch(w, params.id) ?? w.closedBranch), ...body, id: params.id ?? guid(`branch:${body?.name}`), isActive: true })
const equipment = (w) => (w.equipment ??= notices.equipment(w.active))
const announcements = (w) => (w.announcements ??= w.active.length ? notices.announcements(w.active.length) : [])
const holiday = (w, { body }) => {
  const row = { id: guid(`holiday:${body.date}:${body.description}`), date: body.date, description: body.description, locationId: body.locationId, locationName: w.locationName(body.locationId) }
  w.holidays.push(row)
  return row
}

/** «Rollar və icazələr» is open to anybody who may see assignments; here only the administrator can. */
const rolesOf = (w) => access.roles(w.roleRows)

export const companyRoutes = {
  'GET /api/tenant/branding': () => BRANDING,
  'GET /api/tenant/group-companies': () => GROUP_COMPANIES,
  'GET /api/tenant/billing': adminOnly((w) => notices.billing(w.active.length, w.locations.length)),

  'GET /api/admin/locations': (w) => (w.role === 'admin' && w.locations.length ? [...w.branches, w.closedBranch] : w.branches).map(location),
  'POST /api/admin/locations': adminOnly(saveBranch),
  'PUT /api/admin/locations/:id': saveBranch,
  'DELETE /api/admin/locations/:id': adminOnly((_, { params }) => ({ deleted: params.id })),
  'PUT /api/admin/locations/:id/active': adminOnly((w, { params, body }) => ({ ...location(branch(w, params.id)), isActive: body.isActive })),
  'POST /api/admin/locations/:id/static-qr': (w, { params, query }) => {
    const l = branch(w, params.id)
    if (!l) return notFound('LocationNotFound')
    const permanent = query.get('permanent') === 'true'
    return { token: `numune.${l.id}.${'0'.repeat(120)}`, expiresAtUtc: permanent ? null : '2027-02-26T06:42:00Z', locationName: l.name, permanent, validityDays: permanent ? null : Number(query.get('validityDays') ?? 60) }
  },
  'POST /api/admin/locations/:id/invalidate-qr': adminOnly((_, { params }) => ({ locationId: params.id, qrVersion: 2 })),
  'GET /api/admin/non-working-days': adminOnly((w) => w.holidays),
  'POST /api/admin/non-working-days': adminOnly(holiday),
  'DELETE /api/admin/non-working-days/:id': adminOnly((w, { params }) => { w.holidays.splice(w.holidays.findIndex((h) => h.id === params.id), 1); return { deleted: params.id } }),

  'GET /api/admin/shift-plan/locations': (w) => w.branches.map(({ id, name }) => ({ id, name })),
  'GET /api/admin/shift-plan': (w, { query }) => (branch(w, query.get('locationId')) ? planGrid(w, branch(w, query.get('locationId')), query.get('from'), query.get('to')) : notFound('LocationNotFound')),
  'GET /api/admin/shift-plan/changes': (w, { query }) => (branch(w, query.get('locationId')) ? planChanges(w, branch(w, query.get('locationId'))) : []),
  'POST /api/admin/shift-plan/apply': (_, { body }) => {
    const people = body?.employeeIds?.length ?? 0
    return body?.preview
      ? { preview: true, standing: body.standing === true, people, days: people * 5, newDays: people * 3, replacedDays: people * 2, clearedDays: 0, unchangedDays: 0, pastDays: 0, changes: [{ from: 'Öz növbəsi', to: 'Axşam növbəsi 14:00–22:00', count: people * 5 }] }
      : { ok: true, set: people * 5, cleared: 0, unchanged: 0, people, rebuiltDays: 0, rebuildPending: 0, changeId: guid('plan:new') }
  },
  'POST /api/admin/shift-plan/changes/:id/undo': (_, { params }) => ({ ok: true, reverted: 4, kept: 0, rebuiltDays: 0, rebuildPending: 0, changeId: params.id }),

  'GET /api/admin/structures': adminOnly((w) => ({ structures: w.structures, unassigned: w.unassigned })),
  'POST /api/admin/structures': adminOnly(() => ({ ok: true })),
  'PUT /api/admin/structures/assign': adminOnly(() => ({ ok: true })),
  'PUT /api/admin/structures/:id': adminOnly(() => ({ ok: true })),
  'POST /api/admin/structures/:id/archive': adminOnly(() => ({ ok: true })),
  'POST /api/admin/structures/:id/restore': adminOnly(() => ({ ok: true })),
  'GET /api/admin/access/catalogue': adminOnly(access.catalogue),
  'GET /api/admin/access/roles': adminOnly(rolesOf),
  'POST /api/admin/access/roles': adminOnly((_, { body }) => ({ id: guid(`role:${body?.name}`), templateKey: null, isLocked: false, isLegacy: false, activeAssignments: 0, archived: false, ...body })),
  'PUT /api/admin/access/roles/:id': adminOnly((w, { params, body }) => ({ ...rolesOf(w).find((r) => r.id === params.id), ...body })),
  'POST /api/admin/access/roles/:id/archive': adminOnly((w, { params }) => ({ ...rolesOf(w).find((r) => r.id === params.id), archived: true })),
  'POST /api/admin/access/roles/:id/restore': adminOnly((w, { params }) => ({ ...rolesOf(w).find((r) => r.id === params.id), archived: false })),
  'GET /api/admin/access/assignments': adminOnly((w, { query }) => w.roleRows.filter((a) => (!query.get('employeeId') || a.employeeId === query.get('employeeId')) && (!query.get('roleId') || a.roleId === query.get('roleId')))),
  'POST /api/admin/access/assignments': adminOnly(() => ({ created: [], alreadyHeld: 0 })),
  'POST /api/admin/access/assignments/:id/revoke': adminOnly((w, { params }) => {
    const row = w.roleRows.find((a) => a.id === params.id)
    return row ? Object.assign(row, { revokedAtUtc: `${TODAY}T06:42:00Z`, revokedByName: w.me.fullName, canRevoke: false }) : notFound('AssignmentNotFound')
  }),
  'GET /api/admin/access/people': adminOnly((w, { query }) => {
    const q = (query.get('search') ?? '').toLocaleLowerCase('az')
    return w.active.filter((p) => p.fullName.toLocaleLowerCase('az').includes(q)).slice(0, 20).map((p) => ({ id: p.id, fullName: p.fullName, home: p.locationName, position: p.position, isOperator: false }))
  }),
  'GET /api/admin/access/people/:id': adminOnly((w, { params }) => (w.person(params.id) ? access.personAccess(w.person(params.id), w.roleRows) : notFound('EmployeeNotFound'))),
  'GET /api/admin/access/assignable': adminOnly((w, { query }) => access.assignable(w.person(query.get('employeeId')), w.locations, w.structures, w.structureIdOf)),

  'GET /api/admin/announcements': adminOnly(announcements),
  'POST /api/admin/announcements': adminOnly((w, { body }) => {
    const id = guid(`news:${body.message}`)
    announcements(w).unshift({ id, title: body.title ?? null, message: body.message, audience: body.audience, scheduledForUtc: null, recipientCount: w.active.length, isActive: true, createdAtUtc: `${TODAY}T06:42:00Z` })
    return { id }
  }),
  'POST /api/admin/announcements/:id/retire': adminOnly((w, { params }) => Object.assign(announcements(w).find((a) => a.id === params.id) ?? {}, { isActive: false })),
  'DELETE /api/admin/announcements/:id': adminOnly((w, { params }) => { w.announcements = announcements(w).filter((a) => a.id !== params.id); return { deleted: params.id } }),
  'GET /api/announcements': (w) => announcements(w).filter((a) => a.isActive && !a.scheduledForUtc).map(({ id, title, message, createdAtUtc }) => ({ id, title, message, createdAtUtc })),

  'GET /api/admin/daily-report': (w) => (w.locations.length ? notices.dailyReport(w.branches, w.role === 'admin') : { ...notices.dailyReport([], true), recipients: [], deliveries: [] }),
  'POST /api/admin/daily-report/recipients': (_, { body }) => ({ id: guid(`recipient:${body?.name}`), connectLink: 'http://localhost:5317/numune-link' }),
  'PUT /api/admin/daily-report/recipients/:id': (_, { params }) => ({ id: params.id }),
  'DELETE /api/admin/daily-report/recipients/:id': (_, { params }) => ({ removed: params.id }),
  'POST /api/admin/daily-report/recipients/:id/connect-link': () => ({ connectLink: 'http://localhost:5317/numune-link' }),
  'POST /api/admin/daily-report/send-now': () => ({ results: [{ recipientName: 'Baş direktor', sent: true, error: null }] }),
  'GET /api/admin/daily-report/preview': () => raw('<!doctype html><meta charset="utf-8"><body style="font:16px sans-serif;padding:24px"><h1>Gündəlik hesabat</h1><p>Nümunə görünüş.</p>', 'text/html; charset=utf-8'),

  'GET /api/admin/vote-campaigns': adminOnly((w, { query }) => {
    const period = query.get('period') ?? notices.THIS_PERIOD
    return w.active.length ? notices.voteCampaign(period, notices.voteResults(w.locations, w.active, period)) : { period, campaign: null, result: null }
  }),
  'POST /api/admin/vote-campaigns': adminOnly((w) => notices.voteCampaign(notices.THIS_PERIOD, notices.voteResults(w.locations, w.active, notices.THIS_PERIOD))),
  'PUT /api/admin/vote-campaigns/:id': adminOnly((w) => notices.voteCampaign(notices.THIS_PERIOD, notices.voteResults(w.locations, w.active, notices.THIS_PERIOD))),
  'DELETE /api/admin/vote-campaigns/:id': adminOnly((_, { params }) => ({ deleted: params.id })),
  'POST /api/admin/vote-campaigns/:id/reset-votes': adminOnly(() => ({ removedVotes: 58 })),
  'GET /api/vote/results': (w, { query }) => notices.voteResults(w.branches, w.visible, query.get('period') ?? notices.THIS_PERIOD),

  'GET /api/admin/equipment': adminOnly((w, { query }) => {
    const q = (query.get('q') ?? '').toLocaleLowerCase('az')
    return equipment(w).filter((r) => JSON.stringify(r).toLocaleLowerCase('az').includes(q))
  }),
  'GET /api/admin/equipment/by-employee/:id': adminOnly((w, { params }) => equipment(w).filter((r) => r.employeeId === params.id)),
  'POST /api/admin/equipment': adminOnly((w, { body }) => { const r = { ...body, id: guid(`kit:${body.fullName}`), rowNo: body.rowNo ?? equipment(w).length + 1, updatedAtUtc: `${TODAY}T06:42:00Z` }; equipment(w).push(r); return r }),
  'PUT /api/admin/equipment/:id': adminOnly((w, { params, body }) => Object.assign(equipment(w).find((r) => r.id === params.id) ?? {}, body)),
  'DELETE /api/admin/equipment/:id': adminOnly((w, { params }) => { w.equipment = equipment(w).filter((r) => r.id !== params.id); return { deleted: params.id } }),
  'POST /api/admin/equipment/import': adminOnly(() => ({ added: 0, updated: 26, linked: 22, unmatched: [] })),
  // Only the platform's operators have this one; the panel asks nobody else to see it.
  'GET /api/super/me': () => reply(403, null),
}
