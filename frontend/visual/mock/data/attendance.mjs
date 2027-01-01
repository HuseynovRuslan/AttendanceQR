import { addDays, bakuDay, bakuIso, daysBetween, minutesOf, NOW_MS, timeOf, TODAY, weekday } from '../clock.mjs'
import { isWorkday, metresAway } from './company.mjs'
import { leaveOn } from './leaves.mjs'
import { chance, guid, pick, rand, randInt } from './random.mjs'

/**
 * One person's one day — the single source for the board, the dashboard, the tabel, the payroll and every report,
 * so their numbers agree with each other the way the real server's do.
 *
 * The order of the rules follows the backend's AttendanceCalculator: scan → leave → holiday/day off → not started
 * yet → absent.
 */

const LATE_REASONS = ['Tıxac', 'Avtobus gecikdi', 'Uşağı bağçaya apardım', 'Həkim qəbulunda idim, sonra birbaşa işə gəldim']
const EARLY_REASONS = ['Həkim qəbulu', 'Ailə vəziyyəti', 'Rəhbərin icazəsi ilə']

/** What makes today's rows different from an ordinary morning, by desk. */
const TODAY_SPECIAL = {
  '0:1': { in: '08:52' },
  '0:2': { in: '09:31', lateReason: 'Tıxac' },
  '0:3': { blocks: [['07:41', '09:12'], ['09:55', null]] },
  '0:4': { noScan: true },
  '0:7': { absent: true },
  '0:8': { face: 'Mismatch', score: 41 },
  '0:10': { selfCorrected: true, in: '08:30' },
  '1:1': { absent: true, markedBy: 'Nərmin Cəfərova' },
  '1:7': { accuracy: 340 },
  '1:8': { mock: true, face: 'Mismatch', score: 58 },
  '1:9': { offline: true, in: '07:49' },
  '1:10': { in: '07:55', out: '10:20', earlyReason: 'Həkim qəbulu', exit: 'Ok', exitScore: 96 },
  '1:11': { face: 'MultiFace' },
  '1:13': { absent: true },
  '2:3': { face: 'NoFace' },
  '2:4': { face: 'NoReference' },
  '2:5': { face: 'Skipped' },
  '2:7': { face: 'Error', in: '08:57' },
  '2:10': { absent: true },
  '2:11': { face: 'NotChecked', noPhoto: true },
  '3:1': { in: '05:54', out: '10:03', exit: 'Mismatch', exitScore: 37 },
  '3:2': { in: '05:58', out: '10:06', exit: 'NotChecked', exitMissing: 'denied' },
  '3:3': { in: '06:02', out: '10:01', exit: 'NoFace', shared: true },
  '3:4': { in: '06:04', out: '10:05', exit: 'Skipped', shared: true, face: 'Skipped' },
  '3:5': { in: '06:57', out: '10:04', exit: 'Ok', exitScore: 99 },
  '3:6': { blocks: [['06:50', '08:35'], ['08:58', '10:08']], exit: 'Ok', exitScore: 93 },
  '3:7': { field: ['07:48', null] },
  '3:8': { field: ['08:22', null] },
  '3:9': { field: ['07:30', '10:15'] },
  '3:13': { absent: true, markedBy: 'Nərmin Cəfərova' },
  '3:14': { shared: true, accuracy: 128 },
  '4:3': { manualBy: 'Nərmin Cəfərova', noPhoto: true, face: 'NotChecked', in: '09:00' },
  '4:4': { absent: true },
  '4:5': { in: '09:24', out: '10:31', late: true, lateReason: 'Avtobus gecikdi', earlyReason: 'Rəhbərin icazəsi ilə', exit: 'Ok', exitScore: 91 },
  '5:1': { in: '07:46' },
  '5:4': { in: '05:51', out: '10:00', exit: 'MultiFace' },
  '5:5': { in: '06:09', out: '10:02', exit: 'Pending' },
  '5:9': { absent: true },
  '5:10': { in: '07:52', out: '10:28', closedByField: true, field: ['09:05', '10:28'] },
  '6:6': { absent: true },
  '8:3': { in: '08:41', lateReason: LATE_REASONS[3] },
}

export class Attendance {
  constructor({ locations, holidays, leaves, people }) {
    this.locationById = new Map(locations.map((l) => [l.id, l]))
    this.holidays = holidays
    this.leaves = leaves // Map employeeId → leaves; the API changes it when a reason is given
    this.people = people
    this.personById = new Map(people.map((p) => [p.id, p]))
    /** «Qayıb yaz» pressed in this session: `${id}|${day}` → name, or null when the mark was taken off. */
    this.absenceMarks = new Map()
    this.recordOwner = new Map()
    this.cache = new Map()
  }

  /** The hours and the working-day answer for a person on a day. */
  scheduleOn(person, day) {
    const loc = this.locationById.get(person.locationId)
    const s = person.shift
    const dow = weekday(day)
    const hours = s?.dayHours?.[dow] ?? {
      start: person.ownHours?.start ?? s?.shiftStart ?? loc.shiftStart,
      end: person.ownHours?.end ?? s?.shiftEnd ?? loc.shiftEnd,
    }
    const cycle = s?.workCycleDays ? { days: s.workCycleDays, on: s.workCycleOnDays, anchor: s.workCycleAnchor } : person.cycle
    const holiday = this.holidays.find((h) => h.date === day && (!h.locationId || h.locationId === person.locationId))
    const working = cycle
      ? ((daysBetween(cycle.anchor, day) % cycle.days) + cycle.days) % cycle.days < cycle.on
      : isWorkday(s ? s.workDaysMask : loc.workDaysMask, dow)
    return {
      start: hours.start, end: hours.end, second: s?.isSplit ? { start: s.secondShiftStart, end: s.secondShiftEnd } : null,
      name: s?.name ?? null, flexible: s?.isFlexible === true, overnight: minutesOf(hours.end) <= minutesOf(hours.start),
      working: working && !holiday, holiday: holiday?.description ?? null,
    }
  }

  /** Everything about the day; times as UTC ISO strings. */
  dayOf(person, day) {
    const key = `${person.id}|${day}`
    if (day !== TODAY && this.cache.has(key)) return this.cache.get(key)
    const fact = this.compute(person, day)
    if (day !== TODAY) this.cache.set(key, fact)
    return fact
  }

  compute(person, day) {
    const sched = this.scheduleOn(person, day)
    const base = {
      day, sched, status: 'DayOff', leave: null, inUtc: null, outUtc: null, spans: null, worked: 0, late: 0, over: 0, early: 0,
      earlyArrive: 0, special: {}, recordId: null, markedBy: null, field: null, lateReason: null, earlyReason: null,
    }
    if (day > TODAY) return { ...base, status: 'Future' }
    if (day < bakuDay(person.createdAtUtc)) return { ...base, status: 'Onboarding' }

    const special = day === TODAY ? TODAY_SPECIAL[person.seat] ?? {} : {}
    const leave = leaveOn(this.leaves, person.id, day)
    if (leave) {
      const status = leave.type === 'Permission' ? 'Permission' : leave.type === 'Rest' ? 'DayOff' : 'OnLeave'
      return { ...base, status, leave }
    }
    const mark = this.absenceMarks.get(`${person.id}|${day}`)
    if (mark) return { ...base, status: 'Absent', markedBy: mark }
    if (person.isNew) return { ...base, status: 'Onboarding' }
    if (special.absent && mark !== null) return { ...base, status: 'Absent', markedBy: special.markedBy ?? null, special }
    if (special.absent && mark === null) return { ...base, status: special.markedBy ? 'Onboarding' : 'Absent', special }
    if (special.noScan) return { ...base, status: 'DayOff', special }
    if (special.field && !special.in) {
      const [from, to] = special.field
      return { ...base, status: 'Field', special, field: { inUtc: bakuIso(day, from, 20), outUtc: to ? bakuIso(day, to, 41) : null } }
    }
    if (!sched.working && !special.in) return base

    return this.scanned(person, day, sched, special, base)
  }

  scanned(person, day, sched, special, base) {
    const name = `${person.seat}:${day}`
    const start = minutesOf(sched.flexible ? '09:00' : sched.start)
    const end = minutesOf(sched.flexible ? '18:00' : sched.end) + (sched.overnight ? 1440 : 0)
    const nowMinutes = day === TODAY ? (NOW_MS - Date.parse(bakuIso(day, '00:00'))) / 60_000 : Infinity

    // Not a no-show: the shift (and its grace) has not started yet.
    if (!special.in && !special.blocks && start + 10 > nowMinutes) return { ...base, status: 'Pending' }
    if (day !== TODAY && chance(`absent:${name}`, 0.028 + (person.index % 13 === 0 ? 0.09 : 0))) return { ...base, status: 'Absent' }

    const at = (minute, tag) => bakuIso(addDays(day, Math.floor(minute / 1440)), timeOf(minute), randInt(`${tag}:${name}`, 0, 59))
    const lateMinutes = chance(`isLate:${name}`, person.index % 9 === 0 ? 0.3 : 0.07) ? randInt(`late:${name}`, 12, 55) : -randInt(`soon:${name}`, 0, 22) + 4
    const inMinute = special.in ? minutesOf(special.in) : start + lateMinutes
    const late = sched.flexible ? 0 : Math.max(0, inMinute - start)
    const fact = {
      ...base, special, recordId: guid(`record:${person.id}:${day}`),
      inUtc: at(inMinute, 'in'),
      late: late > 10 ? late : 0,
      earlyArrive: sched.flexible ? 0 : Math.max(0, start - inMinute),
      lateReason: special.lateReason ?? (late > 10 && chance(`why:${name}`, 0.5) ? pick(`whyText:${name}`, LATE_REASONS) : null),
    }
    this.recordOwner.set(fact.recordId, { person, day })

    if (special.blocks) {
      const spans = special.blocks.map(([a, b]) => ({ inAtUtc: bakuIso(day, a, 12), outAtUtc: b ? bakuIso(day, b, 37) : null }))
      return this.close(fact, { inUtc: spans[0].inAtUtc, outUtc: spans[0].outAtUtc, spans })
    }
    if (special.out) return this.close(fact, { outUtc: bakuIso(day, special.out, 9), earlyReason: special.earlyReason })
    if (day === TODAY) return { ...fact, status: 'Incomplete' }

    // A past day nobody closed: zero hours until an admin sets the exit.
    if (chance(`open:${name}`, 0.006)) return { ...fact, status: 'Incomplete' }
    if (sched.second) {
      const a = minutesOf(sched.second.start) + randInt(`in2:${name}`, -9, 6)
      const b = minutesOf(sched.second.end) + randInt(`out2:${name}`, -2, 14)
      const firstOut = at(end + randInt(`out:${name}`, 0, 9), 'out')
      return this.close(fact, { outUtc: firstOut, spans: [{ inAtUtc: fact.inUtc, outAtUtc: firstOut }, { inAtUtc: at(a, 'in2'), outAtUtc: at(b, 'out2') }] })
    }
    const leftEarly = chance(`leftEarly:${name}`, 0.05)
    const outMinute = end + (leftEarly ? -randInt(`early:${name}`, 25, 130) : randInt(`over:${name}`, 0, 24) + (chance(`long:${name}`, 0.06) ? 75 : 0))
    return this.close(fact, {
      outUtc: at(outMinute, 'out'),
      over: sched.flexible ? 0 : Math.max(0, outMinute - end),
      early: sched.flexible ? 0 : Math.max(0, end - outMinute),
      earlyReason: leftEarly && chance(`whyEarly:${name}`, 0.6) ? pick(`whyEarlyText:${name}`, EARLY_REASONS) : null,
    })
  }

  /** Adds the end of a day: the exit, the hours and the status that follows from them. */
  close(fact, { inUtc = fact.inUtc, outUtc, spans = null, over = 0, early = 0, earlyReason = null }) {
    const minutes = (a, b) => (a && b ? Math.round((Date.parse(b) - Date.parse(a)) / 60_000) : 0)
    const worked = spans ? spans.reduce((sum, s) => sum + minutes(s.inAtUtc, s.outAtUtc), 0) : minutes(inUtc, outUtc)
    const open = spans ? spans.some((s) => !s.outAtUtc) : !outUtc
    return {
      ...fact, inUtc, outUtc, spans, worked, over, early, earlyReason,
      status: open ? 'Incomplete' : fact.late || fact.special.late ? 'Late' : 'OnTime',
    }
  }

  /** A line of GET /api/reports/today. */
  boardRow(person, day) {
    const f = this.dayOf(person, day)
    const loc = this.locationById.get(person.locationId)
    const x = f.special
    const has = !!f.recordId
    const face = !has ? 'NotChecked' : x.face ?? pastFace(person, day)
    const where = has || f.field ? metresAway(`${person.seat}:${day}`, loc.latitude, loc.longitude, f.field ? 2600 : Math.min(loc.radiusMeters, 90)) : null
    const lastOut = f.spans ? f.spans[f.spans.length - 1].outAtUtc : f.outUtc
    const exit = has && f.outUtc ? x.exit ?? (day === TODAY ? 'Ok' : pastFace(person, `${day}x`)) : null
    const mayRevert = f.leave && f.leave.fromDate === f.leave.toDate
    const field = f.field ?? (x.field ? { inUtc: bakuIso(day, x.field[0], 20), outUtc: x.field[1] ? bakuIso(day, x.field[1], 41) : null } : null)
    return {
      employeeId: person.id, employeeName: person.fullName, locationId: person.locationId, locationName: person.locationName,
      status: f.status, checkInAtUtc: f.inUtc, checkOutAtUtc: f.outUtc,
      recordId: f.recordId, hasPhoto: has && !x.noPhoto && !person.photoExempt,
      faceMatchScore: face === 'Ok' ? x.score ?? randInt(`score:${person.seat}:${day}`, 88, 100) : face === 'Mismatch' ? x.score ?? 46 : null,
      faceMatchStatus: face,
      checkOutFaceMatchStatus: exit, checkOutFaceMatchScore: exit === 'Ok' || exit === 'Mismatch' ? x.exitScore ?? 94 : null,
      hasCheckOutPhoto: !!exit && !x.exitMissing, checkOutPhotoMissing: x.exitMissing ?? null,
      lateArrivalReason: f.lateReason, earlyDepartureReason: f.earlyReason, wasOffline: x.offline === true,
      checkInLatitude: has ? where.latitude : null, checkInLongitude: has ? where.longitude : null,
      checkInAccuracyMeters: has ? x.accuracy ?? randInt(`acc:${person.seat}:${day}`, 6, 48) : null,
      checkOutAccuracyMeters: f.outUtc ? randInt(`acc2:${person.seat}:${day}`, 6, 40) : null,
      checkInMockLocation: has ? (x.mock ? true : chance(`android:${person.seat}`, 0.5) ? false : null) : null, checkOutMockLocation: null,
      leaveType: f.leave?.type ?? null, leaveAssignedBy: f.leave?.createdBy ?? null, leaveId: mayRevert ? f.leave.id : null,
      position: person.position, paperEmployer: person.paperEmployer, paperSite: person.paperSite,
      blocks: f.spans?.length ?? 1, blockSpans: f.spans && f.spans.length > 1 ? f.spans : null, lastCheckOutAtUtc: lastOut ?? null,
      workedMinutes: has ? f.worked : null, manualBy: x.manualBy ?? null, closedByFieldVisit: x.closedByField === true,
      sharedDevice: person.canShareDevice, selfCorrected: x.selfCorrected === true, isFlexible: f.sched.flexible,
      fieldCheckInAtUtc: field?.inUtc ?? null, fieldVisitId: field ? guid(`visit:${person.seat}`) : null, fieldCheckOutAtUtc: field?.outUtc ?? null,
      fieldCheckInLatitude: field ? where.latitude : null, fieldCheckInLongitude: field ? where.longitude : null,
      absenceMarkedBy: f.markedBy,
      shiftStart: f.sched.flexible ? null : f.sched.start, shiftEnd: f.sched.flexible ? null : f.sched.end, shiftName: f.sched.name,
      secondShiftStart: f.sched.second?.start ?? null, secondShiftEnd: f.sched.second?.end ?? null,
    }
  }
}

/** On an ordinary day almost every face matches; a few do not. */
function pastFace(person, day) {
  if (person.photoExempt) return 'NotChecked'
  const r = rand(`face:${person.seat}:${day}`)
  return r < 0.965 ? 'Ok' : r < 0.978 ? 'NoFace' : r < 0.988 ? 'Mismatch' : r < 0.994 ? 'Skipped' : 'NotChecked'
}
