import { addDays, bakuIso, minutesAgo, minutesOf, timeOf, TODAY, weekday } from '../clock.mjs'
import { metresAway } from './company.mjs'
import { chance, guid, pick, randInt } from './random.mjs'

/** Things people ask for or do outside the poster: hours off, site and field visits, corrections, change requests, tasks. */

const REASONS = ['Həkim qəbulu', 'Uşağın məktəb iclası', 'ASAN xidmətə müraciət', 'Ailə vəziyyəti', 'Bank işləri', 'Mənzilə usta gəlir, qapını açmaq üçün bir nəfər evdə olmalıdır']

/** «Saatlıq icazə», newest first, in every state. */
export function hourlyLeaves(people, decider) {
  const bySeat = new Map(people.map((p) => [p.seat, p]))
  const row = (key, p, date, from, to, status, extra = {}) => ({
    id: guid(`hourly:${key}`), employeeId: p.id, employeeName: p.fullName, locationName: p.locationName, date, from, to,
    minutes: minutesOf(to) - minutesOf(from), isPaid: chance(`paid:${key}`, 0.6), reason: pick(`hourlyWhy:${key}`, REASONS), status,
    createdAtUtc: bakuIso(addDays(date, -1), timeOf(randInt(`hourlyAt:${key}`, 540, 1050))), requestedByName: null,
    decidedByName: status === 'Pending' || status === 'Cancelled' ? null : decider, decidedAtUtc: status === 'Pending' || status === 'Cancelled' ? null : bakuIso(addDays(date, -1), '18:10'),
    decisionNote: null, own: false, ...extra,
  })
  const fixed = [
    ['0:1', TODAY, '15:00', '17:00', 'Pending', { createdAtUtc: minutesAgo(26) }],
    ['1:14', TODAY, '14:00', '16:30', 'Pending', { createdAtUtc: minutesAgo(74), reason: REASONS[5] }],
    ['4:8', addDays(TODAY, 1), '09:00', '11:00', 'Pending', { createdAtUtc: minutesAgo(130) }],
    ['6:8', addDays(TODAY, 2), '16:00', '17:30', 'Pending', { createdAtUtc: minutesAgo(900) }],
    ['2:3', TODAY, '12:00', '14:00', 'Approved', { requestedByName: decider }],
    ['5:9', TODAY, '10:00', '11:30', 'Approved', {}],
    ['0:13', addDays(TODAY, -3), '13:00', '17:00', 'Rejected', { decisionNote: 'Həmin gün inventarizasiya var, başqa günə keçirək.' }],
    ['3:13', addDays(TODAY, -4), '08:00', '10:00', 'Cancelled', {}],
    ['7:2', addDays(TODAY, -5), '15:00', '18:00', 'Revoked', { decisionNote: 'İşçi günün sonuna qədər işlədi.' }],
  ].flatMap(([seat, date, from, to, status, extra]) => (bySeat.get(seat) ? [row(`${seat}:${date}`, bySeat.get(seat), date, from, to, status, extra)] : []))
  const past = people.filter((p) => p.index % 6 === 1).flatMap((p) => {
    const date = addDays('2026-12-01', randInt(`hourlyDay:${p.seat}`, 0, 22))
    if (weekday(date) === 0) return []
    const start = randInt(`hourlyFrom:${p.seat}`, 18, 30) * 30
    return [row(`past:${p.seat}`, p, date, timeOf(start), timeOf(start + 30 * randInt(`hourlyLen:${p.seat}`, 2, 7)), 'Approved')]
  })
  return [...fixed, ...past].sort((a, b) => (a.createdAtUtc < b.createdAtUtc ? 1 : -1))
}

/** «Obyekt ziyarətləri» — a selfie and a position, once per visit. */
export function siteVisits(people, locations, structureOf, decider) {
  const goers = people.filter((p) => !p.isNew && p.index % 11 === 4).slice(0, 14)
  const faces = ['Verified', 'Verified', 'Verified', 'Mismatch', 'Verified', 'NoFace', 'Pending', 'Verified', 'NoReference', 'MultiFace', 'Unverifiable', 'Skipped', 'Verified', 'Verified']
  const notes = [null, 'Avadanlığın təhvil-təslimi', null, 'Müştəri ilə görüş', 'Sayğacların oxunması və aktın imzalanması; ikinci mərtəbənin açarı mühafizədədir']
  return goers.flatMap((p, i) => [0, 1, 2].map((n) => {
    const key = `site:${p.seat}:${n}`
    const face = n === 0 ? faces[i] : 'Verified'
    const day = addDays(TODAY, -n * 2)
    const visited = n === 0 ? minutesAgo(8 + i * 13) : bakuIso(day, timeOf(600 + i * 25))
    const review = n === 1 && i % 5 === 1 ? 'Approved' : n === 2 && i % 7 === 3 ? 'Rejected' : 'None'
    const status = review === 'Approved' ? 'Approved' : review === 'Rejected' ? 'Rejected' : face === 'Verified' ? 'Verified' : face === 'Pending' ? 'Pending' : 'NeedsReview'
    const near = locations[(i + n) % locations.length]
    const offline = i === 5 && n === 0
    return {
      id: guid(key), employeeId: p.id, employeeName: p.fullName, position: p.position, locationName: p.locationName, structureName: structureOf(p.locationId),
      visitedAtUtc: visited, receivedAtUtc: visited, faceCheckedAtUtc: face === 'Pending' ? null : visited, wasOffline: offline, clockAdjusted: false, syncedLate: offline,
      ...metresAway(key, near.latitude, near.longitude, 1800), accuracyMeters: i === 7 ? 260 : randInt(`${key}:acc`, 5, 40), lowAccuracy: i === 7,
      mockLocation: i === 3 && n === 0 ? true : null, note: notes[(i + n) % notes.length], status, faceStatus: review === 'None' ? face : 'Mismatch',
      faceScore: face === 'Verified' ? randInt(`${key}:score`, 90, 99) : face === 'Mismatch' ? 43 : null, review,
      reviewedByName: review === 'None' ? null : decider, reviewedAtUtc: review === 'None' ? null : bakuIso(day, '18:20'),
      reviewNote: review === 'Rejected' ? 'Şəkildə başqa adam görünür.' : null, photoAvailable: n < 2, photoExpired: n === 2, own: false,
    }
  })).sort((a, b) => (a.visitedAtUtc < b.visitedAtUtc ? 1 : -1))
}

const PLACES = ['Dəniz kənarı park, 3-cü giriş', 'Yaşıl məhəllə, 14 nömrəli bina', 'Köhnə körpü yanında nasos stansiyası', 'Yeni yaşayış kompleksinin yeraltı dayanacağı və texniki otaqları', 'Mərkəzi bazar arxası']
const TODO = ['Sahəni süpürmək', 'Zibil qablarını boşaltmaq', 'İşdən əvvəl və sonra şəkil çəkmək', 'Aktı imzalatmaq']

/** «Sahə ziyarətləri» of one day. The desks 3:7, 3:8, 3:9 and 5:10 are the ones the today board shows as «Sahədə». */
export function fieldVisits(people, attendance, day, decider) {
  const bySeat = new Map(people.map((p) => [p.seat, p]))
  const today = day === TODAY
  const plan = today
    ? [['3:7', 'CheckedIn', '07:48', null], ['3:8', 'CheckedIn', '08:22', null], ['3:9', 'Completed', '07:30', '10:15'], ['5:10', 'Completed', '09:05', '10:28'],
      ['4:7', 'Assigned', null, null], ['1:12', 'Assigned', null, null], ['5:13', 'Cancelled', null, null]]
    : weekday(day) === 0 ? [] : [['3:7', 'Completed', '08:02', '16:40'], ['3:9', 'CheckedIn', '07:44', null], ['4:7', 'Completed', '10:15', '12:35']]
  return plan.flatMap(([seat, status, from, to], i) => {
    const p = bySeat.get(seat)
    if (!p) return []
    const loc = attendance.locationById.get(p.locationId)
    const key = today ? `visit:${seat}` : `visit:${seat}:${day}`
    const target = metresAway(`target:${key}`, loc.latitude, loc.longitude, 3200)
    const at = metresAway(key, target.latitude, target.longitude, 140)
    const self = i === 2 || i === 3
    const items = i % 3 === 2 ? 0 : 4
    return [{
      id: guid(key), employeeId: p.id, employeeName: p.fullName, phone: p.phoneNumber, locationId: p.locationId, locationName: p.locationName,
      assignedByName: self ? null : decider, selfReported: self, status, targetLabel: PLACES[i % PLACES.length],
      targetLatitude: self ? null : target.latitude, targetLongitude: self ? null : target.longitude, targetRadiusMeters: self ? null : 150,
      checkInAtUtc: from ? bakuIso(day, from, 20) : null, checkInLatitude: from ? at.latitude : null, checkInLongitude: from ? at.longitude : null,
      checkInDistanceMeters: from && !self ? (i === 1 ? 640 : 48) : null, checkOutAtUtc: to ? bakuIso(day, to, 41) : null,
      checkOutLatitude: to ? at.latitude : null, checkOutLongitude: to ? at.longitude : null, durationMinutes: to ? minutesOf(to) - minutesOf(from) : null,
      hasCheckInPhoto: !!from, hasCheckOutPhoto: !!to, hasWorkPhoto: status === 'Completed', reviewOk: !today && i === 1 ? false : !today && i === 0 ? true : null,
      reviewedAtUtc: !today && i < 2 ? bakuIso(day, '18:05') : null, reviewNote: !today && i === 1 ? 'Şəkildə görülən iş aydın deyil, təkrar çəkilsin.' : null,
      checklistTotal: items, checklistDone: items && (status === 'Completed' ? 4 : status === 'CheckedIn' ? 2 : 0), note: i === 0 ? 'Açar mühafizə otağındadır.' : null,
    }]
  })
}

export const visitChecklist = (visit) => ({
  items: TODO.slice(0, visit?.checklistTotal ?? 0).map((label, n) => ({
    id: guid(`todo:${visit.id}:${n}`), label, sortOrder: n, isDone: n < visit.checklistDone, doneAtUtc: n < visit.checklistDone ? visit.checkInAtUtc : null,
  })),
})

/** «Çıxışı unutmuşam» requests waiting for a yes or a no. */
export function missedCheckouts(people) {
  const bySeat = new Map(people.map((p) => [p.seat, p]))
  return [['1:2', -1, '22:05', 'Telefonun batareyası bitdi, posterə baxa bilmədim', 1], ['4:9', -2, '18:00', 'Unutdum', 4], ['5:13', -3, '17:10', 'Avtobusa tələsirdim', 2]].flatMap(([seat, offset, out, reason, monthlyCount]) => {
    const p = bySeat.get(seat)
    const date = addDays(TODAY, offset)
    return p ? [{ id: guid(`missed:${seat}`), employeeName: p.fullName, locationName: p.locationName, attendanceDate: date, requestedCheckOutAtUtc: bakuIso(date, out), reason, requestedAtUtc: bakuIso(addDays(date, 1), '08:12'), monthlyCount }] : []
  })
}

/** Days with a check-in and no check-out, the newest first. */
export function openRecords(attendance, people) {
  const rows = []
  for (let back = 1; back <= 40; back++) {
    const day = addDays(TODAY, -back)
    for (const p of people) {
      const f = attendance.dayOf(p, day)
      if (f.status === 'Incomplete') rows.push({ recordId: f.recordId, employeeId: p.id, employeeName: p.fullName, locationName: p.locationName, attendanceDate: day, checkInAtUtc: f.inUtc, closable: true, flexible: f.sched.flexible })
    }
  }
  return rows
}

/** «Öz düzəlişləri» — somebody with rights corrected their own day. */
export function selfCorrections(people, admin) {
  const bySeat = new Map(people.map((p) => [p.seat, p]))
  const row = (seat, date, kind, before, after, reason, awaitsApproval, decision) => {
    const p = bySeat.get(seat)
    if (!p) return []
    const at = (t) => (t ? bakuIso(date, t) : null)
    return [{
      id: guid(`self:${seat}:${date}`), employeeId: p.id, employeeName: p.fullName, date, kind, checkInBeforeUtc: at(before[0]), checkOutBeforeUtc: at(before[1]),
      checkInAfterUtc: at(after[0]), checkOutAfterUtc: at(after[1]), reason, atUtc: bakuIso(date, date === TODAY ? '10:05' : '18:44'), awaitsApproval,
      decision: decision ? { ...decision, byName: admin.fullName, atUtc: bakuIso(addDays(date, 1), '09:20') } : null, mayDecide: awaitsApproval && p.id !== admin.id,
    }]
  }
  return {
    needsApproval: true, approverAvailable: true,
    items: [
      ...row('0:10', TODAY, 'Update', ['09:26', null], ['08:30', null], 'Səhər müştəridə idim, posterə sonra çatdım', false, null),
      ...row('1:0', '2026-12-25', 'MissedCheckout', ['07:55', null], ['07:55', '17:20'], 'Çıxışı unutmuşdum', true, null),
      ...row('5:0', '2026-12-22', 'Create', [null, null], ['08:00', '17:00'], 'Telefon təmirdə idi, bütün gün «Narıncı bağ» filialında olmuşam', true, null),
      ...row('2:0', '2026-12-16', 'CloseOpen', ['09:03', null], ['09:03', '19:00'], 'Açıq qalmış gün', false, { approved: true, reason: 'Kamera ilə yoxlanıldı' }),
      ...row('6:0', '2026-12-09', 'ClearCheckout', ['08:31', '12:02'], ['08:31', null], 'Səhvən çıxış edilib', false, { approved: false, reason: 'Həmin saatda obyektdə olmayıb' }),
    ],
  }
}

/** «Tapşırıqlar» board: open, important, late, done, given to somebody. */
export function tasks(people) {
  const bySeat = new Map(people.map((p) => [p.seat, p]))
  return [
    ['Yanvar növbələrini təsdiqləmək', false, true, TODAY, '0:0', '0:2'],
    ['Köhnə QR posterləri yığıb yenisini asmaq (Mərkəzi anbar, Zirvə mağazası və Gümüş tədbirlər zalı)', false, false, '2026-12-24', '0:0', '1:0'],
    ['Yeni işçilərin telefonlarını yoxlamaq', false, true, '2026-12-29', '1:0', null],
    ['Tabeli mühasibata göndərmək', false, false, '2026-12-31', '0:0', '0:6'],
    ['Bayram günlərini təqvimə yazmaq', true, false, '2026-12-21', '0:0', '0:0'],
    ['Soyuducu otağın temperatur jurnalı', false, false, null, '6:0', '6:3'],
    ['Əlcək və forma sifarişi', true, false, null, '5:0', null],
  ].flatMap(([title, isDone, isImportant, dueDate, by, to], i) => (bySeat.get(by) ? [{
    id: guid(`task:${title}`), title, isDone, isImportant, dueDate, by: bySeat.get(by).fullName, at: minutesAgo(200 + i * 900),
    assignedToEmployeeId: bySeat.get(to)?.id ?? null, assignedToName: bySeat.get(to)?.fullName ?? null,
  }] : []))
}

// ── change requests («Təsdiq mərkəzi») ───────────────────────────────────────────────────────────────────────

const NEW_PEOPLE = [
  ['Ruslana', 'Abbasova', 'Təmizlik işçisi', 3, 'Pending', 55], ['Kənan', 'Göyüşov', 'Fəhlə', 5, 'Pending', 1720], ['Məlahətxanım', 'Şükürova-Bünyadzadə', 'Soyuducu avadanlıqlarının quraşdırılması və təmiri üzrə baş mütəxəssis', 6, 'Pending', 240],
  ['Vüsal', 'Novruzov', 'Mühafizəçi', 1, 'Approved', 4300], ['Sona', 'İmanova', 'Kassir', 2, 'Rejected', 5900], ['Tərlan', 'Orucov', 'Sürücü', 1, 'Cancelled', 7300], ['Rəşad', 'Kazımov', 'Texnik', 4, 'Approved', 11_000],
]

export function approvalRequests(locations, people, me) {
  if (!people.length) return []
  const bySeat = new Map(people.map((p) => [p.seat, p]))
  return NEW_PEOPLE.filter((r) => locations[r[3]]).map(([firstName, lastName, position, branch, status, ago], i) => {
    const asker = bySeat.get(i === 3 ? '0:0' : i % 2 ? '1:0' : '3:0') ?? me
    const loc = locations[branch]
    const decided = status !== 'Pending'
    const id = guid(`request:${i}`)
    const item = {
      id, number: i === 3 ? null : 48 - i, type: 'EmployeeCreate', status, direct: i === 3, locationId: loc.id, locationName: loc.name, subject: `${firstName} ${lastName}`,
      requestedBy: asker.fullName, requestedByMe: asker.id === me.id, createdAtUtc: minutesAgo(ago), decidedBy: decided ? 'Nərmin Cəfərova' : null,
      decidedAtUtc: decided ? minutesAgo(ago - 190) : null, decisionNote: status === 'Rejected' ? 'Bu nömrə başqa işçidədir — düzəldib yenidən göndərin.' : null,
      waitingOver24h: !decided && ago > 1440, canDecide: !decided && me.role === 'Admin', canCancel: !decided && asker.id === me.id,
    }
    const event = (kind, at, actor, note = null) => ({ kind, atUtc: at, actor, note, data: null })
    return {
      request: item, contactsHidden: false, note: i === 0 ? 'Sabahdan işə başlayır, zəhmət olmasa bu gün baxın.' : null, decisionNote: item.decisionNote,
      employeeId: status === 'Approved' ? guid(`approved:${i}`) : null,
      payload: {
        firstName, lastName, fatherName: 'Tofiq', phoneNumber: String(7000 + i).padStart(9, '0'), email: null, position, birthDate: `199${i}-04-1${i}`,
        locationId: loc.id, scheduleId: null, fullName: `${firstName} ${lastName}`,
      },
      history: [
        event(item.direct ? 'Direct' : 'Created', item.createdAtUtc, asker.fullName),
        ...(decided && !item.direct ? [event(status, item.decidedAtUtc, status === 'Cancelled' ? asker.fullName : 'Nərmin Cəfərova', item.decisionNote)] : []),
        ...(status === 'Approved' ? [event('Applied', item.decidedAtUtc, null)] : []),
      ],
    }
  })
}
