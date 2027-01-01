import { addDays, TODAY } from './clock.mjs'
import * as access from './data/access.mjs'
import { Attendance } from './data/attendance.mjs'
import { buildHolidays, buildLocations, buildSchedules, buildStructures, CLOSED_BRANCH } from './data/company.mjs'
import { buildLeaves, groupByPerson, leaveOn } from './data/leaves.mjs'
import { centre } from './data/notices.mjs'
import { ADMIN_ID, buildPeople, MANAGER_ID, TIMEKEEPER_ID, WORKER_ID } from './data/people.mjs'
import * as requests from './data/requests.mjs'
import * as roster from './data/roster.mjs'

/**
 * Everything one run of the harness knows: the company, its people, and the lists the pages change while they are open.
 * A new world per browser context, so one screenshot never sees another one's clicks.
 */
export function buildWorld({ role, scenario, size }) {
  const full = buildLocations(size)
  const fullPeople = buildPeople(full, buildSchedules(full))
  // The signed-in person exists even in an empty company: they are the one looking at it.
  const meId = { admin: ADMIN_ID, manager: MANAGER_ID, restricted: TIMEKEEPER_ID, employee: WORKER_ID }[role]
  const me = fullPeople.active.find((p) => p.id === meId)
  const admin = fullPeople.active[0]

  const empty = scenario === 'empty'
  const locations = empty ? [] : full
  const schedules = empty ? [] : buildSchedules(full)
  const active = empty ? [] : fullPeople.active
  const left = empty ? [] : fullPeople.left
  const { structures, unassigned } = empty ? { structures: [], unassigned: [] } : buildStructures(full)
  const structureIdOf = (locationId) => structures.find((s) => s.locations.some((l) => l.id === locationId))?.id ?? null
  const structureName = (locationId) => structures.find((s) => s.locations.some((l) => l.id === locationId))?.name ?? null
  const holidays = empty ? [] : buildHolidays(full)
  const leaves = buildLeaves(active, active.filter((p) => p.role !== 'Employee'))
  const byPerson = groupByPerson(leaves)
  const attendance = new Attendance({ locations, holidays, leaves: byPerson, people: active })

  // Whose branches this role may see. A manager runs theirs; the timekeeper is given two.
  const mine = role === 'manager' ? me.managedLocationIds : role === 'restricted' ? [full[3].id, full[5].id] : role === 'admin' ? locations.map((l) => l.id) : [me.locationId]
  const branches = locations.filter((l) => mine.includes(l.id))
  const visible = active.filter((p) => mine.includes(p.locationId))
  const roleRows = access.assignments(active, structures, admin)

  const world = {
    role, scenario, size, me, admin, locations, closedBranch: CLOSED_BRANCH, schedules, structures, unassigned, structureIdOf, structureName, holidays, active, left, leaves,
    attendance, branches, visible, roleRows,
    access: access.myAccess(role, { branches, structureIdOf }),
    locationName: (id) => full.find((l) => l.id === id)?.name ?? null,
    person: (id) => [...fullPeople.active, ...fullPeople.left].find((p) => p.id === id),
    leaveOn: (id, day) => leaveOn(byPerson, id, day),
    // Lists a page can change; every write below in api.mjs touches these and nothing else.
    tasks: requests.tasks(active), hourly: requests.hourlyLeaves(visible, admin.fullName), sites: requests.siteVisits(visible, branches, structureName, admin.fullName),
    missed: requests.missedCheckouts(visible), corrections: requests.selfCorrections(visible, admin), approvals: requests.approvalRequests(locations, active, me).filter((a) => branches.some((b) => b.id === a.request.locationId)),
    deviceChanges: roster.deviceChanges(visible), pinResets: roster.pinResets(visible), bindings: roster.deviceBindings(visible), notes: centre(attendance, visible), read: new Set(),
  }

  /** «Sərbəst gün» changes are felt at once: the board, the counters and the leave list read the same map. */
  world.addLeave = (person, type, fromDate, toDate, note, id) => {
    const row = { id, employeeId: person.id, employeeName: person.fullName, fromDate, toDate, type, note, createdAtUtc: `${addDays(TODAY, 0)}T06:42:00Z`, createdBy: me.fullName }
    leaves.unshift(row)
    byPerson.set(person.id, [row, ...(byPerson.get(person.id) ?? [])])
    attendance.cache.clear()
    return row
  }
  world.removeLeave = (id) => {
    const row = leaves.find((l) => l.id === id)
    if (!row) return false
    leaves.splice(leaves.indexOf(row), 1)
    byPerson.set(row.employeeId, byPerson.get(row.employeeId).filter((l) => l !== row))
    attendance.cache.clear()
    return true
  }
  return world
}
