import { addDays, bakuIso, TODAY } from '../clock.mjs'
import { chance, guid, pick, randInt } from './random.mjs'

/** Leaves that cover today, by desk — so the today board shows every kind of reason. */
const TODAY_LEAVES = [
  { seat: '0:6', type: 'Vacation', from: -6, to: 8, note: 'İllik məzuniyyət' },
  { seat: '4:2', type: 'Vacation', from: -2, to: 11, note: null },
  { seat: '6:4', type: 'Vacation', from: 0, to: 13, note: 'Yeni il məzuniyyəti — əvəzedici təyin olunub, açarlar növbə rəisindədir' },
  { seat: '7:3', type: 'Vacation', from: -10, to: 3, note: null },
  { seat: '5:8', type: 'Sick', from: -3, to: 4, note: 'Xəstəlik vərəqəsi təqdim olunub' },
  { seat: '6:7', type: 'Sick', from: -1, to: 1, note: null },
  { seat: '4:1', type: 'Unpaid', from: -4, to: 15, note: 'Ailə vəziyyəti ilə əlaqədar' },
  { seat: '2:6', type: 'BusinessTrip', from: -1, to: 2, note: 'Regional mərkəzə avadanlıq təhvili' },
  { seat: '6:5', type: 'BusinessTrip', from: 0, to: 4, note: null },
  // One day long: the board may change or take these off in place (they carry leaveId).
  { seat: '1:6', type: 'Sick', from: 0, to: 0, note: null },
  { seat: '0:9', type: 'Permission', from: 0, to: 0, note: 'Saat 14:00-a qədər' },
  { seat: '7:4', type: 'Permission', from: 0, to: 0, note: null },
  { seat: '2:8', type: 'Rest', from: 0, to: 0, note: 'Şənbə günü əlavə işlədiyi üçün' },
  { seat: '5:11', type: 'Rest', from: 0, to: 0, note: null },
]

/** Single days off earlier this month — some people ask more often than others, which is what the statistics rank. */
const PERMISSIONS = [['1:2', '2026-12-03'], ['1:2', '2026-12-10'], ['1:2', '2026-12-17'], ['3:4', '2026-12-08'], ['3:4', '2026-12-21'], ['5:2', '2026-12-09'], ['5:2', '2026-12-22'], ['0:3', '2026-12-11'], ['2:3', '2026-12-15'], ['4:6', '2026-12-18'], ['6:1', '2026-12-23']]

const NOTES = [null, null, null, 'Ərizə əsasında', 'Toy mərasimi', 'Həkim qəbulu', 'Sənəd işləri']

/** All leave records, newest first — the shape of GET /api/admin/leaves plus who filed them. */
export function buildLeaves(people, filers) {
  const rows = []
  const add = (person, type, fromDate, toDate, note, key) => rows.push({
    id: guid(`leave:${key}`),
    employeeId: person.id,
    employeeName: person.fullName,
    fromDate, toDate, type, note,
    createdAtUtc: bakuIso(addDays(fromDate, -randInt(`filed:${key}`, 0, 6)), '11:20'),
    createdBy: pick(`filer:${key}`, filers).fullName,
  })

  const bySeat = new Map(people.map((p) => [p.seat, p]))
  for (const l of TODAY_LEAVES) {
    const person = bySeat.get(l.seat)
    if (person) add(person, l.type, addDays(TODAY, l.from), addDays(TODAY, l.to), l.note, `today:${l.seat}`)
  }

  for (const [seat, day] of PERMISSIONS) {
    const person = bySeat.get(seat)
    if (person) add(person, 'Permission', day, day, pick(`why:${seat}:${day}`, NOTES), `ask:${seat}:${day}`)
  }

  const taken = new Set(TODAY_LEAVES.map((l) => l.seat))
  for (const person of people) {
    if (person.isNew) continue
    // The last three months: at most one leave a month each, never touching today (those are listed above).
    for (const [month, first] of [['okt', '2026-10-01'], ['noy', '2026-11-01'], ['dek', '2026-12-01']]) {
      const key = `${month}:${person.seat}`
      if (!chance(`off:${key}`, 0.13)) continue
      const type = pick(`offType:${key}`, ['Vacation', 'Sick', 'Sick', 'Permission', 'Permission', 'Unpaid', 'BusinessTrip', 'Rest'])
      const length = { Vacation: 9, Sick: 3, Unpaid: 4, BusinessTrip: 2, Permission: 0, Rest: 0 }[type]
      const from = addDays(first, randInt(`offDay:${key}`, 0, 13))
      if (addDays(from, length) >= '2026-12-24' && taken.has(person.seat)) continue
      add(person, type, from, addDays(from, length), pick(`offNote:${key}`, NOTES), key)
    }
    // A few planned ahead.
    if (chance(`ahead:${person.seat}`, 0.04)) add(person, 'Vacation', '2027-01-11', '2027-01-24', null, `ahead:${person.seat}`)
  }
  return rows.sort((a, b) => (a.fromDate < b.fromDate ? 1 : a.fromDate > b.fromDate ? -1 : a.employeeName.localeCompare(b.employeeName)))
}

/** The leave covering a day for one person, or undefined. */
export function leaveOn(leavesByPerson, employeeId, day) {
  return leavesByPerson.get(employeeId)?.find((l) => l.fromDate <= day && day <= l.toDate)
}

export function groupByPerson(leaves) {
  const map = new Map()
  for (const l of leaves) {
    if (!map.has(l.employeeId)) map.set(l.employeeId, [])
    map.get(l.employeeId).push(l)
  }
  return map
}
