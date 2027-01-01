import { addDays, bakuIso, minutesAgo, TODAY } from '../clock.mjs'
import { guid, randInt } from './random.mjs'

/** What the panel tells people: the bell, the notification centre, announcements, the daily report, votes, equipment, the bill. */

/** Newest scans of today, in or out — the bell's «Son hərəkətlər» and the centre are both built from them. */
function todaysScans(attendance, people) {
  return people.flatMap((p) => {
    const f = attendance.dayOf(p, TODAY)
    const rows = []
    if (f.inUtc) rows.push({ p, f, at: f.inUtc, isIn: true })
    if (f.outUtc) rows.push({ p, f, at: f.outUtc, isIn: false })
    return rows
  }).sort((a, b) => (a.at < b.at ? 1 : -1))
}

export function bell({ attendance, people, deviceChanges, pinResets, openRecords, problemsToday, birthdays }) {
  const items = [
    ...deviceChanges.map((d) => ({ type: 'PendingDeviceChange', message: `${d.employeeName} — yeni cihaz təsdiqi gözləyir`, linkTo: '/admin/device-changes' })),
    ...(pinResets.length ? [{ type: 'PendingPinReset', message: `${pinResets.length} PIN sıfırlama tələbi gözləyir`, linkTo: '/admin/pin-resets' }] : []),
    ...(problemsToday ? [{ type: 'Problems', message: `${problemsToday} rədd edilmiş skan (bu gün)`, linkTo: '/admin/problems' }] : []),
    ...(openRecords.length ? [{ type: 'OpenRecords', message: `${openRecords.length} gün çıxış edilməyib`, linkTo: '/admin/open-records' }] : []),
    ...birthdays.filter((b) => b.isToday).map((b) => ({ type: 'Birthday', message: `🎂 Bu gün ${b.fullName}-in doğum günüdür!`, linkTo: '/admin/birthdays' })),
    ...birthdays.filter((b) => b.day === Number(TODAY.slice(8)) + 1).map((b) => ({ type: 'Birthday', message: `🎂 Sabah ${b.fullName}-in doğum günüdür`, linkTo: '/admin/birthdays' })),
  ]
  const activity = todaysScans(attendance, people).slice(0, 12).map((s) => ({
    message: `${s.p.fullName} — ${s.isIn ? 'giriş etdi' : 'çıxış etdi'}`, at: s.at, isIn: s.isIn, linkTo: `/admin/employees/${s.p.id}`,
  }))
  return { totalCount: items.length, items, activity }
}

const TEXT = {
  'attendance.check_in': (s) => ['İşçi giriş etdi', `${s.p.fullName} işə giriş etdi.`],
  'attendance.check_out': (s) => ['İşçi çıxış etdi', `${s.p.fullName} işdən çıxış etdi.`],
  'attendance.late': (s) => ['İşçi gecikdi', `${s.p.fullName} işə ${s.f.late} dəqiqə gecikdi.`],
}

/** The notification centre's lines. The six newest are unread. */
export function centre(attendance, people) {
  const lines = todaysScans(attendance, people).flatMap((s) => (s.isIn && s.f.late ? ['attendance.late', 'attendance.check_in'] : [s.isIn ? 'attendance.check_in' : 'attendance.check_out']).map((typeKey) => ({ s, typeKey })))
  return lines.map(({ s, typeKey }, i) => {
    const [title, body] = TEXT[typeKey](s)
    return {
      id: guid(`note:${s.p.seat}:${typeKey}`), typeKey, title, body, subjectEmployeeId: s.p.id, subjectName: s.p.fullName, locationId: s.p.locationId, branchName: s.p.locationName,
      occurredAtUtc: s.at, wasOffline: s.f.special.offline === true && s.isIn, minutes: typeKey === 'attendance.late' ? s.f.late : null, url: `/admin/employees/${s.p.id}`,
      createdAtUtc: s.at, readAtUtc: i < 6 ? null : s.at, eventId: guid(`event:${s.p.seat}:${s.isIn}`),
    }
  })
}

export const preferences = (branches, companyWide) => ({
  category: 'attendance', eligible: true, companyWide,
  types: [
    { key: 'attendance.check_in', label: 'İşə giriş', description: 'İşçi giriş etdikdə bildiriş alın.', enabled: true },
    { key: 'attendance.check_out', label: 'İşdən çıxış', description: 'İşçi çıxış etdikdə bildiriş alın.', enabled: false },
    { key: 'attendance.late', label: 'Gecikmə', description: 'İşçi işə gecikdikdə bildiriş alın.', enabled: true },
  ],
  branchMode: 'selected', locationIds: branches.slice(0, 3).map((b) => b.id), channels: { inApp: true, push: true, web: true }, branches, updatedAtUtc: '2026-12-14T08:05:00Z',
})

export const announcements = (headcount) => [
  ['Yeni il iş qrafiki', '31 dekabr, 1 və 2 yanvar qeyri-iş günüdür. Növbəli əməkdaşların qrafiki «Növbələr» bölməsində göstərilib.', 'All', null, true, 160],
  ['Təlim', 'Sabah saat 11:00-da Baş ofisdə təhlükəsizlik təlimi keçiriləcək. İştirak bütün anbar əməkdaşları üçün məcburidir.', 'Selected', '2026-12-29T05:00:00Z', true, 45],
  [null, 'Zəhmət olmasa çıxışı unutmayın.', 'AtWork', null, true, 3100],
  ['Forma paylanması', 'Yeni qış formaları Mərkəzi anbardadır, ölçünüzü növbə rəisinə bildirin.', 'NotAtWork', null, false, 21_000],
].map(([title, message, audience, scheduledForUtc, isActive, ago]) => ({
  id: guid(`news:${message}`), title, message, audience, scheduledForUtc, recipientCount: audience === 'All' ? headcount : Math.min(headcount, randInt(`reach:${message}`, 12, 60)),
  isActive, createdAtUtc: minutesAgo(ago),
}))

export function dailyReport(locations, whole) {
  const recipients = [
    { name: 'Baş direktor', locationIds: [], time: '09:30', linked: true, linkedAtUtc: '2026-11-18T06:10:00Z', linkPending: false },
    { name: 'Regional xidmət və logistika üzrə direktor müavini', locationIds: locations.slice(4, 7).map((l) => l.id), time: '10:00', linked: true, linkedAtUtc: '2026-12-02T09:44:00Z', linkPending: false },
    { name: 'Anbar rəhbəri', locationIds: locations.slice(1, 2).map((l) => l.id), time: null, linked: false, linkedAtUtc: null, linkPending: true },
  ].filter((r) => whole || r.locationIds.length).map((r) => ({ id: guid(`recipient:${r.name}`), ...r }))
  const line = (recipientName, back, status, extra = {}) => ({
    id: guid(`delivery:${recipientName}:${back}`), recipientName, date: addDays(TODAY, -back), kind: 'scheduled', status, attempts: status === 'failed' ? 5 : 1, lastError: null,
    createdAtUtc: bakuIso(addDays(TODAY, -back), '09:30'), sentAtUtc: status === 'sent' ? bakuIso(addDays(TODAY, -back), '09:30', 14) : null, ...extra,
  })
  return {
    canWholeCompany: whole, botConfigured: true, botUsername: 'dalga_numune_bot', recipients,
    deliveries: recipients.length ? [
      line(recipients[0].name, 0, 'sent'), line(recipients.at(-1).name, 0, 'pending', { id: guid('delivery:waiting') }), line(recipients[0].name, 1, 'failed', { lastError: 'Telegram cavab vermədi' }),
      line(recipients[0].name, 1, 'sent', { id: guid('delivery:manual'), kind: 'manual' }), line(recipients[0].name, 2, 'sent'),
    ] : [],
  }
}

// ── «Ayın işçisi» ────────────────────────────────────────────────────────────────────────────────────────────

/** A period is the first day of its month: «2026-12-01». */
export const THIS_PERIOD = `${TODAY.slice(0, 7)}-01`
const LAST_PERIOD = '2026-11-01'

export function voteResults(locations, people, period) {
  const branches = locations.slice(0, 12).map((l) => {
    const votes = people.filter((p) => p.locationId === l.id && !p.isNew).slice(1, 7)
      .map((p) => ({ employeeId: p.id, fullName: p.fullName, votes: randInt(`votes:${period}:${p.seat}`, 0, 9) }))
      .filter((r) => r.votes).sort((a, b) => b.votes - a.votes || a.fullName.localeCompare(b.fullName, 'az'))
    return { locationId: l.id, locationName: l.name, results: votes }
  }).filter((b) => b.results.length)
  return {
    period, open: period === THIS_PERIOD, votesCast: branches.reduce((n, b) => n + b.results.reduce((m, r) => m + r.votes, 0), 0), branches,
    winners: branches.map((b) => ({ locationId: b.locationId, employeeId: b.results[0].employeeId, votes: b.results[0].votes })),
  }
}

export function voteCampaign(period, results) {
  const open = period === THIS_PERIOD
  const month = period.slice(0, 7)
  if (!open && period !== LAST_PERIOD) return { period, campaign: null, result: null }
  const nameOf = (w) => results.branches.find((b) => b.locationId === w.locationId)
  return {
    period,
    campaign: {
      id: guid(`campaign:${period}`), period, startsOn: `${month}-25`, endsOn: open ? '2026-12-30' : `${month}-29`, startsAt: '09:00', endsAt: '18:00', minCandidates: 2, minVotesToDecide: 3,
      excludedPositions: ['Ofis meneceri'], votesCast: results.votesCast, isOpen: open, state: open ? 'open' : 'finished', notified: true,
    },
    result: open ? null : {
      winners: results.winners.map((w) => ({ locationName: nameOf(w).locationName, employeeId: w.employeeId, fullName: nameOf(w).results[0].fullName, votes: w.votes })),
      noVotes: !results.votesCast, belowMinimum: false, minVotesToDecide: 3, votesCast: results.votesCast,
    },
  }
}

// ── «Avadanlıq» and «Abunəlik» ───────────────────────────────────────────────────────────────────────────────

const KIT = [
  ['1 ədəd masaüstü ofis kompüteri, 2 ədəd monitor HP 27"', 'HP ProDesk, 16 GB', 'HP 27" ×2', null],
  ['1 ədəd noutbuk Lenovo', null, null, 'siçan, çanta'],
  ['1 ədəd noutbuk, 1 ədəd monitor Dell 24', null, 'Dell 24"', 'klaviatura dəsti'],
  ['1 ədəd masaüstü kompüter, 1 ədəd printer', 'Yığma, 8 GB', 'Samsung 22"', 'printer Canon'],
  ['1 ədəd planşet', null, null, null],
  [null, null, null, null],
]

export function equipment(people) {
  const holders = people.filter((p) => p.branch < 3 || p.role === 'Manager').filter((p) => p.index % 2 === 0).slice(0, 26)
  return holders.map((p, i) => {
    const [text, systemUnit, monitor, otherEquipment] = KIT[i % KIT.length]
    const linked = i % 7 !== 5
    return {
      id: guid(`kit:${p.seat}`), rowNo: i + 1, fullName: `${p.lastName} ${p.firstName} ${p.fatherName}`, position: p.position, area: p.locationName, equipment: text,
      systemUnit, monitor, otherEquipment, employeeId: linked ? p.id : null, updatedAtUtc: '2026-12-10T07:15:00Z',
    }
  })
}

/** Prices are the invented kind: round numbers, only their arithmetic matters. */
export function billing(headcount, branchCount) {
  const month = (year, m, employees, isPaid) => ({
    year, month: m, amount: employees * 2 + branchCount * 10, employeeCount: employees, isPaid, paidAtUtc: isPaid ? `${year}-${String(m).padStart(2, '0')}-06T10:00:00Z` : null, note: null,
  })
  return {
    plan: null, packageByHeadcount: 'Biznes', onTrial: false, trialEndsAtUtc: null, trialDaysLeft: 0, trialEnded: false, employees: headcount, locations: branchCount,
    maxEmployees: 150, maxLocations: null,
    monthly: { amount: headcount * 2 + branchCount * 10, isNegotiated: false, formulaAmount: headcount * 2 + branchCount * 10, ratePerEmployee: 2, employeeTotal: headcount * 2, locationFee: 10, locationTotal: branchCount * 10 },
    invoices: headcount ? [month(2026, 12, headcount, false), month(2026, 11, 106, true), month(2026, 10, 104, true), month(2026, 9, 101, true)] : [],
  }
}
