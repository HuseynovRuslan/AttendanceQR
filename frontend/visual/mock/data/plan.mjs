import { addDays, bakuIso, eachDay, TODAY, weekday } from '../clock.mjs'
import { guid, pick } from './random.mjs'

/** «Növbələr» → the plan grid: who is on which shift each day, with planned days, rest days and what really happened. */

const localTime = (iso) => (iso ? new Date(Date.parse(iso) + 4 * 3_600_000).toISOString().slice(11, 16) : null)

/** A few people have days planned by hand: a cover shift, or «İstirahət». */
function plannedOn(person, day, shifts) {
  if (person.role !== 'Employee' || person.shift?.isFlexible) return null
  if (person.index % 5 === 2 && [2, 3].includes(weekday(day))) return shifts.find((s) => s.key === 'evening')
  if (person.index % 7 === 3 && weekday(day) === 5) return 'rest'
  return null
}

export function planGrid(world, location, from, to) {
  const { attendance, schedules, active } = world
  const shifts = schedules.filter((s) => !s.locationId || s.locationId === location.id)
  const employees = active.filter((p) => p.locationId === location.id).map((p) => ({
    id: p.id, name: p.fullName, position: p.position, role: p.role, scheduleId: p.shift?.id ?? null,
    days: eachDay(from, to).map((date) => {
      const own = attendance.scheduleOn(p, date)
      const f = attendance.dayOf(p, date)
      const plan = plannedOn(p, date, shifts)
      const rest = plan === 'rest'
      const shift = rest ? null : plan ?? p.shift
      const flexible = !rest && !plan && own.flexible
      const working = rest ? false : (plan ? true : own.working || own.flexible) && !own.holiday
      const start = plan?.shiftStart ?? own.start
      const end = plan?.shiftEnd ?? own.end
      return {
        date, kind: plan ? (rest ? 'rest' : 'plan') : working ? 'base' : 'off', scheduleId: shift?.id ?? null, shift: rest ? 'İstirahət' : shift?.name ?? null,
        start: rest || flexible ? null : start, end: rest || flexible ? null : end, overnight: !rest && !flexible && end <= start, flexible, working,
        holiday: own.holiday, leave: f.leave?.type ?? world.leaveOn(p.id, date)?.type ?? null, checkIn: localTime(f.inUtc), checkOut: localTime(f.outUtc),
      }
    }),
  }))
  return {
    locationId: location.id, from, to, today: TODAY, employees,
    schedules: shifts.map((s) => ({ id: s.id, name: s.name, start: s.shiftStart, end: s.shiftEnd, overnight: s.isOvernight, locationId: s.locationId, flexible: s.isFlexible })),
  }
}

/** «Dəyişikliklər» — the last saves, one of them already taken back. */
export function planChanges(world, location) {
  const people = world.active.filter((p) => p.locationId === location.id && p.role === 'Employee').slice(0, 5)
  if (!people.length) return []
  const items = (n, before, after) => people.slice(0, n).map((p, i) => ({ employee: p.fullName, date: addDays(TODAY, i + 1), standing: false, before, after }))
  const change = (key, at, summary, list, extra = {}) => ({
    id: guid(`plan:${location.id}:${key}`), at, by: world.admin.fullName, summary, people: list.length, days: list.length, isUndo: false, undoneAt: null, undoneBy: null, undoable: true, items: list, more: 0, ...extra,
  })
  return [
    change('a', bakuIso(TODAY, '09:58'), `${Math.min(4, people.length)} işçi, 29.12–01.01: Axşam növbəsi`, items(4, 'Öz növbəsi', 'Axşam növbəsi 14:00–22:00'), { more: 3 }),
    change('b', bakuIso('2026-12-24', '17:20'), '1 işçi, 25.12: İstirahət', items(1, 'Öz növbəsi', 'İstirahət')),
    change('c', bakuIso('2026-12-21', '11:05'), '2 işçi, 22.12: Səhər təmizliyi', items(2, 'Öz növbəsi', 'Səhər təmizliyi 06:00–10:00'), { undoneAt: bakuIso('2026-12-21', '11:40'), undoneBy: world.admin.fullName, undoable: false }),
  ]
}

/** One person's planned days, for the profile card. */
export function overridesOf(world, person) {
  const evening = world.schedules.find((s) => s.key === 'evening')
  if (!evening || person.index % 3 !== 0) return []
  return [2, 5].map((n) => ({
    id: guid(`override:${person.seat}:${n}`), date: addDays(TODAY, n), scheduleId: evening.id, scheduleName: evening.name, shiftStart: evening.shiftStart, shiftEnd: evening.shiftEnd,
    note: pick(`overrideNote:${person.seat}:${n}`, [null, 'Yoldaşını əvəz edir']),
  }))
}
