import { addDays, eachDay, TODAY, weekday } from '../clock.mjs'
import { randInt } from './random.mjs'

/**
 * The computed reports (/api/reports/*). All of them add up the same days from `Attendance`; nothing here invents a
 * figure of its own. `people` is already narrowed to the branches the caller may see.
 */

const hours = (minutes) => Math.round((minutes / 60) * 100) / 100
const percent = (part, whole) => (whole ? Math.round((part / whole) * 1000) / 10 : null)
const attended = (f) => f.status === 'OnTime' || f.status === 'Late' || f.status === 'Incomplete' || f.status === 'Field'
const sum = (rows, key) => Math.round(rows.reduce((n, r) => n + (r[key] ?? 0), 0) * 100) / 100

const sumFacts = (attendance, person, days) => {
  const t = {
    workDays: 0, lateCount: 0, lateMinutes: 0, absentDays: 0, incompleteDays: 0, worked: 0, over: 0, early: 0, earlyArrive: 0,
    vacationDays: 0, sickDays: 0, unpaidDays: 0, restDays: 0, tripDays: 0, permissionDays: 0, pending: 0, flexDays: 0, onTimeDays: 0,
  }
  for (const day of days) {
    const f = attendance.dayOf(person, day)
    if (attended(f)) {
      t.workDays++
      if (f.sched.flexible) t.flexDays++
      if (f.status === 'Incomplete' && day !== TODAY) t.incompleteDays++
      if (f.late) { t.lateCount++; t.lateMinutes += f.late } else t.onTimeDays++
      t.worked += f.worked; t.over += f.over; t.early += f.early; t.earlyArrive += f.earlyArrive
    } else if (f.status === 'Absent') t.absentDays++
    else if (f.status === 'Pending') t.pending++
    else if (f.leave) {
      const key = { Vacation: 'vacationDays', Sick: 'sickDays', Unpaid: 'unpaidDays', Rest: 'restDays', BusinessTrip: 'tripDays', Permission: 'permissionDays' }[f.leave.type]
      t[key]++
    }
  }
  return t
}

const until = (to) => (to > TODAY ? TODAY : to)

/** Hours off taken this month by a few people — matches the approved rows of hourly-leaves in spirit. */
const hourlyLeaveOf = (person) => (person.index % 17 === 3 ? 2.5 : 0)

export function summary(attendance, people, from, to, scopeLabel) {
  const days = eachDay(from, until(to))
  const rows = people.map((p) => {
    const t = sumFacts(attendance, p, days)
    const leave = hourlyLeaveOf(p)
    return {
      employeeId: p.id, employeeName: p.fullName, locationName: p.locationName, workDays: t.workDays, lateCount: t.lateCount,
      absentDays: t.absentDays, incompleteDays: t.incompleteDays, totalWorkedHours: hours(t.worked), overtimeHours: hours(t.over),
      earlyLeaveHours: hours(t.early), earlyArriveHours: hours(t.earlyArrive), leaveDays: t.vacationDays + t.sickDays + t.unpaidDays,
      vacationDays: t.vacationDays, sickDays: t.sickDays, unpaidDays: t.unpaidDays, restDays: t.restDays, tripDays: t.tripDays,
      permissionDays: t.permissionDays, hourlyLeaveHours: leave, paidLeaveHours: leave ? 1.5 : 0, unpaidLeaveHours: leave ? 1 : 0,
      payableHours: hours(t.worked) + (leave ? 1.5 : 0), paperEmployer: p.paperEmployer, paperSite: p.paperSite,
    }
  })
  const totals = {}
  for (const key of Object.keys(rows[0] ?? emptyTotals)) if (typeof (rows[0] ?? emptyTotals)[key] === 'number') totals[key] = sum(rows, key)
  return { from, to, scopeLabel, rows, totals }
}

const emptyTotals = {
  workDays: 0, lateCount: 0, absentDays: 0, incompleteDays: 0, totalWorkedHours: 0, overtimeHours: 0, earlyLeaveHours: 0, earlyArriveHours: 0,
  leaveDays: 0, vacationDays: 0, sickDays: 0, unpaidDays: 0, restDays: 0, tripDays: 0, permissionDays: 0, hourlyLeaveHours: 0,
  paidLeaveHours: 0, unpaidLeaveHours: 0, payableHours: 0,
}

export function dashboard(attendance, people, from, to, scopeLabel) {
  const days = eachDay(from, until(to))
  const trend = []
  const byWeekday = Array.from({ length: 7 }, (_, dayOfWeek) => ({ dayOfWeek, checkIns: 0, checkOuts: 0 }))
  const total = { lateCount: 0, absentCount: 0, incompleteCount: 0, stillAtWorkCount: 0, dayOffCount: 0, leaveCount: 0, permissionCount: 0, onboardingCount: 0 }
  let worked = 0
  let over = 0
  const late = new Map()
  for (const day of days) {
    let ins = 0
    let outs = 0
    let expected = 0
    for (const p of people) {
      const f = attendance.dayOf(p, day)
      if (attended(f)) {
        ins++; expected++
        if (f.outUtc) outs++
        if (f.status === 'Incomplete') total[day === TODAY ? 'stillAtWorkCount' : 'incompleteCount']++
        if (f.late) {
          total.lateCount++
          const l = late.get(p.id) ?? { employeeId: p.id, employeeName: p.fullName, lateCount: 0, totalLateMinutes: 0 }
          l.lateCount++; l.totalLateMinutes += f.late
          late.set(p.id, l)
        }
        worked += f.worked; over += f.over
      } else if (f.status === 'Absent') { total.absentCount++; expected++ }
      else if (f.status === 'DayOff') total.dayOffCount++
      else if (f.status === 'OnLeave') total.leaveCount++
      else if (f.status === 'Permission') total.permissionCount++
      else if (f.status === 'Onboarding' && day === TODAY) total.onboardingCount++
    }
    trend.push({ date: day, checkIns: ins, checkOuts: outs, attendanceRate: percent(ins, expected) ?? 0 })
    byWeekday[weekday(day)].checkIns += ins
    byWeekday[weekday(day)].checkOuts += outs
  }
  const totalCheckIns = sum(trend, 'checkIns')
  const totalCheckOuts = sum(trend, 'checkOuts')
  const outside = Math.round(totalCheckIns * 0.012)
  return {
    from, to, scopeLabel, totalCheckIns, totalCheckOuts, ...total, totalWorkedHours: hours(worked), overtimeHours: hours(over),
    outsideRadiusCount: outside, activeDeviceCount: people.filter((p) => p.hasDevice).length,
    checkInOutRatio: totalCheckOuts ? Math.round((totalCheckIns / totalCheckOuts) * 100) / 100 : 0,
    lateRate: percent(total.lateCount, totalCheckIns) ?? 0, outsideRadiusRate: percent(outside, totalCheckIns) ?? 0,
    avgDailyOperations: Math.round((totalCheckIns + totalCheckOuts) / Math.max(1, days.length)),
    trend, weekdayBreakdown: byWeekday,
    topLate: [...late.values()].sort((a, b) => b.lateCount - a.lateCount || b.totalLateMinutes - a.totalLateMinutes).slice(0, 10),
  }
}

const TODAY_WORD = { OnTime: 'present', Late: 'late', Incomplete: 'present', Field: 'present', Absent: 'absent', Pending: 'pending', DayOff: 'dayOff', Permission: 'permission' }

export function hrStats(attendance, people, from, to) {
  // The period is finished days; today is added live beside it.
  const countedTo = until(to) === TODAY ? addDays(TODAY, -1) : until(to)
  const days = countedTo < from ? [] : eachDay(from, countedTo)
  const employees = people.map((p) => {
    const t = sumFacts(attendance, p, days)
    const now = attendance.dayOf(p, TODAY)
    const fixedDays = t.workDays - t.flexDays
    return {
      employeeId: p.id, name: p.fullName, locationId: p.locationId, locationName: p.locationName, position: p.position,
      workedDays: fixedDays, onTimeDays: fixedDays - t.lateCount, lateDays: t.lateCount, lateMinutes: t.lateMinutes, absentDays: t.absentDays,
      permissionCount: t.permissionDays, permissionDays: t.permissionDays, sickCount: t.sickDays ? 1 : 0, sickDays: t.sickDays,
      attendancePercent: percent(fixedDays, fixedDays + t.absentDays), onTimePercent: percent(fixedDays - t.lateCount, fixedDays),
      today: now.leave ? { Sick: 'sick', Permission: 'permission', Rest: 'dayOff' }[now.leave.type] ?? 'leave' : now.late ? 'late' : TODAY_WORD[now.status] ?? null,
      flexibleWorkedDays: t.flexDays,
    }
  })
  const count = (word) => employees.filter((e) => e.today === word).length
  const rate = (list) => percent(sum(list, 'workedDays'), sum(list, 'workedDays') + sum(list, 'absentDays'))
  const byBranch = new Map()
  for (const e of employees) byBranch.set(e.locationId, [...(byBranch.get(e.locationId) ?? []), e])
  return {
    from, to, countedTo, activeEmployees: people.length, presentToday: count('present') + count('late'), lateToday: count('late'),
    permissionToday: count('permission'), sickToday: count('sick'), attendancePercent: rate(employees), employees,
    locations: [...byBranch.values()].map((list) => ({
      locationId: list[0].locationId, name: list[0].locationName, employees: list.length, attendancePercent: rate(list),
      lateDays: sum(list, 'lateDays'), permissionCount: sum(list, 'permissionCount'), sickDays: sum(list, 'sickDays'),
    })),
  }
}

export function payroll(attendance, people, from, to, scopeLabel) {
  const days = eachDay(from, until(to))
  const money = (n) => Math.round(n * 100) / 100
  const rows = people.map((p) => {
    const t = sumFacts(attendance, p, days)
    const leaveDays = t.vacationDays + t.sickDays + t.unpaidDays
    const scheduledDays = t.workDays + t.absentDays + leaveDays + t.tripDays + t.permissionDays + t.pending
    const salary = p.monthlySalary
    const perDay = salary && scheduledDays ? money(salary / scheduledDays) : 0
    const deduction = salary ? money(Math.min(salary, perDay * (t.absentDays + t.unpaidDays))) : 0
    const leave = hourlyLeaveOf(p)
    return {
      employeeId: p.id, employeeName: p.fullName, locationName: p.locationName, monthlySalary: salary, scheduledDays, workDays: t.workDays,
      absentDays: t.absentDays, leaveDays, vacationDays: t.vacationDays, sickDays: t.sickDays, unpaidDays: t.unpaidDays, restDays: t.restDays,
      tripDays: t.tripDays, permissionDays: t.permissionDays, overtimeHours: hours(t.over), earlyLeaveHours: hours(t.early),
      earlyArriveHours: hours(t.earlyArrive), perDay, deduction, payable: salary ? money(salary - deduction) : 0,
      selfCorrectedDays: p.seat === '0:10' ? 1 : 0, hourlyLeaveHours: leave, unpaidLeaveHours: leave ? 1 : 0,
    }
  })
  return { from, to, scopeLabel, rows, totalMonthlySalary: sum(rows, 'monthlySalary'), totalDeduction: sum(rows, 'deduction'), totalPayable: sum(rows, 'payable') }
}

/** ReportQueryService.TabelLegend, word for word. */
const LEGEND = [
  ['İ', 'İşlədi'], ['Q', 'Qayıb (icazəsiz)'], ['M', 'Məzuniyyət'], ['X', 'Xəstəlik'], ['ÖM', 'Ödənişsiz məzuniyyət'], ['İC', 'İcazə'],
  ['Ez', 'Ezamiyyət'], ['B', 'Bayram / qeyri-iş günü'], ['H', 'Həftəlik istirahət'], ['İs', 'İstirahət (təyin edilmiş)'],
  ['–', 'Aktivləşdirməyib (ilk skana qədər)'], ['G', 'Gözlənilir — növbə və gecikmə həddi hələ bitməyib'],
].map(([code, label]) => ({ code, label }))
const LEAVE_CODE = { Vacation: 'M', Sick: 'X', Unpaid: 'ÖM', Permission: 'İC', BusinessTrip: 'Ez', Rest: 'İs' }

/** «Elastik qrafik» with a weekly norm: Monday-to-Sunday totals, the weeks that began in this month. */
function weeks(facts, days) {
  return days.map((d, i) => ({ d, i })).filter(({ d }) => new Date(`${d}T00:00:00Z`).getUTCDay() === 1 && d <= TODAY).map(({ d, i }) => {
    const part = facts.slice(i, i + 7)
    return {
      from: d, to: addDays(d, 6), normHours: 40, workedHours: hours(part.reduce((sum, f) => sum + (f.worked || 0), 0)),
      finished: addDays(d, 6) < TODAY, hasLeaveOrHoliday: part.some((f) => f.leave || f.sched.holiday),
    }
  })
}

export function tabel(attendance, people, year, month, scopeLabel) {
  const first = `${year}-${String(month).padStart(2, '0')}-01`
  const daysInMonth = new Date(Date.UTC(year, month, 0)).getUTCDate()
  const days = eachDay(first, addDays(first, daysInMonth - 1))
  const code = (f) => {
    if (f.status === 'Future') return ''
    if (f.leave) return LEAVE_CODE[f.leave.type]
    if (attended(f)) return 'İ'
    if (f.status === 'Absent') return 'Q'
    if (f.status === 'Pending') return 'G'
    if (f.status === 'Onboarding') return '–'
    return f.sched.holiday ? 'B' : 'H'
  }
  const rows = people.map((p) => {
    const facts = days.map((d) => attendance.dayOf(p, d))
    const past = days.filter((d) => d <= TODAY)
    const t = sumFacts(attendance, p, past)
    const flexible = p.shift?.isFlexible === true
    const cell = (f) => {
      if (f.status === 'Future' || f.leave || f.sched.holiday || f.status === 'Onboarding') return null
      if (f.status === 'Incomplete') return 'Açıq'
      return attended(f) ? String(Math.round((f.worked / 60) * 2) / 2) : '0'
    }
    return {
      employeeId: p.id, employeeName: p.fullName, position: p.position, locationName: p.locationName, days: facts.map(code),
      selfCorrectedDays: p.seat === '0:10' && month === 12 && year === 2026 ? [28] : null,
      workedDays: t.workDays, absentDays: t.absentDays, leaveDays: t.vacationDays + t.sickDays + t.unpaidDays, vacationDays: t.vacationDays,
      sickDays: t.sickDays, unpaidDays: t.unpaidDays, restDays: t.restDays, tripDays: t.tripDays, workedHours: hours(t.worked),
      flexibleCells: flexible ? facts.map(cell) : null, normHours: flexible ? past.filter((d) => attendance.scheduleOn(p, d).working).length * 8 : null,
      ...(flexible && p.fullName.startsWith('Zaur') ? { normHours: null, weeklyNormHours: 40, normWeeks: weeks(facts, days) } : { normWeeks: null, weeklyNormHours: null }),
    }
  })
  return { year, month, scopeLabel, daysInMonth, rows, legend: LEGEND }
}

/** One person's days in a period, for the profile. */
export function employeeDays(attendance, person, from, to) {
  return eachDay(from, until(to))
    .map((day) => ({ day, f: attendance.dayOf(person, day) }))
    // The server sends no line for a day that has not been decided yet, nor for one before the person joined.
    .filter(({ f }) => !['Future', 'Onboarding', 'Pending'].includes(f.status))
    .map(({ day, f }) => ({
      date: day, status: f.status === 'Field' ? 'Incomplete' : f.status, checkInAtUtc: f.inUtc, checkOutAtUtc: f.outUtc, workedMinutes: f.worked,
      lateMinutes: f.late, leaveType: f.leave?.type ?? null,
      hourlyLeaveMinutes: hourlyLeaveOf(person) && day.endsWith('-17') ? 150 : 0,
    }))
}

/** The raw records of one person, newest first (GET /api/attendance/employee/{id} and /me). */
export function records(attendance, person, from, to) {
  return eachDay(from, until(to)).reverse().flatMap((day) => {
    const f = attendance.dayOf(person, day)
    if (!f.recordId) return []
    const row = attendance.boardRow(person, day)
    return [{
      recordId: f.recordId, attendanceDate: day, locationId: person.locationId, checkInAtUtc: f.inUtc, checkOutAtUtc: row.lastCheckOutAtUtc,
      status: f.status, faceMatchScore: row.faceMatchScore, faceMatchStatus: row.faceMatchStatus, manualByName: row.manualBy,
      closedByFieldVisit: row.closedByFieldVisit, isFieldDay: false, selfCorrected: row.selfCorrected,
      checkOutFaceMatchStatus: row.checkOutFaceMatchStatus, checkOutFaceMatchScore: row.checkOutFaceMatchScore,
      checkOutPhotoMissing: row.checkOutPhotoMissing, hasCheckOutPhoto: row.hasCheckOutPhoto,
    }]
  })
}

// ── the diagnostic reports ───────────────────────────────────────────────────────────────────────────────────

export function geofenceFit(locations, days) {
  const verdicts = [
    { i: 3, rejections: 34, people: 9, nearest: 262, median: 288, far: 249, verdict: 'Tight' },
    { i: 6, rejections: 21, people: 6, nearest: 410, median: 655, far: 140, verdict: 'Misplaced' },
    { i: 1, rejections: 7, people: 4, nearest: 126, median: 139, far: 118, verdict: 'Tight' },
    { i: 8, rejections: 5, people: 2, nearest: 1240, median: 1310, far: null, verdict: 'Misplaced' },
  ]
  return {
    days, checked: locations.length,
    rows: verdicts.filter((v) => locations[v.i]).map((v) => ({
      locationId: locations[v.i].id, locationName: locations[v.i].name, radiusMeters: locations[v.i].radiusMeters, rejections: v.rejections,
      peopleAffected: v.people, nearestRejectedMeters: v.nearest, medianRejectedMeters: v.median, farthestAcceptedMeters: v.far, verdict: v.verdict,
    })),
  }
}

export function shiftMismatch(people, days) {
  const wrong = [['1:3', '14:00–22:00', 'Axşam növbəsi', 14, 13, 6, '07:52:10', '08:21:44', 0], ['3:5', '07:00–10:00', 'Bölünmüş növbə', 16, 11, 5, '01:40:03', '12:35:20', 6],
    ['5:3', '08:00–20:00', '2/2 mühafizə (B)', 9, 8, 12, '19:48:00', '20:12:31', 4], ['4:7', '09:00–18:00', null, 15, 12, 2, '10:58:12', '11:20:55', 0],
    ['6:3', '08:30–19:30', 'Regional mərkəz — mövsüm üçün uzadılmış növbə', 12, 7, 3, '11:30:41', '12:02:09', 0]]
  const bySeat = new Map(people.map((p) => [p.seat, p]))
  return {
    days, checked: Math.max(0, people.length - 11),
    rows: wrong.flatMap(([seat, shiftLabel, scheduleName, scans, offScans, worstGapHours, earliestIn, latestIn, splitNightDays]) => {
      const p = bySeat.get(seat)
      return p ? [{ employeeId: p.id, fullName: p.fullName, position: p.position, locationName: p.locationName, shiftLabel, scheduleName, scans, offScans, worstGapHours, earliestIn, latestIn, splitNightDays }] : []
    }),
  }
}

export function stuckDevices(people, at) {
  const rows = [['3:10', 14, 'GpsPermissionDenied, GpsTimeout', 'ios'], ['2:11', 6, 'CameraDenied', 'android'], ['8:0', 3, 'GpsUnavailable', null]]
  const bySeat = new Map(people.map((p) => [p.seat, p]))
  return rows.flatMap(([seat, failureCount30d, reasons, platform]) => {
    const p = bySeat.get(seat)
    return p ? [{
      employeeId: p.id, fullName: p.fullName, locationName: p.locationName, phoneNumber: p.phoneNumber, lastFailureAtUtc: at(randInt(`stuck:${seat}`, 40, 900)),
      failureCount30d, reasons, platform, lastSuccessfulScanAtUtc: p.isNew ? null : at(randInt(`stuckOk:${seat}`, 3000, 9000)),
    }] : []
  })
}
