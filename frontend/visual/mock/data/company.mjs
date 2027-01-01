import { guid, rand, randInt } from './random.mjs'

/** The invented customer: «Dalğa MMC» and everything it owns that is not a person. */

/** An invented mark: dark waves on nothing, the hardest case for a dark top bar. */
const LOGO = `data:image/svg+xml,${encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" width="64" height="64" viewBox="0 0 64 64" fill="none" stroke="#0B2E4A" stroke-width="6" stroke-linecap="round"><path d="M8 24c8-10 16-10 24 0s16 10 24 0"/><path d="M8 42c8-10 16-10 24 0s16 10 24 0"/></svg>')}`

/** The loud pink is deliberate: the panel must ignore the company's colour, and this proves it. */
export const BRANDING = { displayName: 'Dalğa MMC', color: '#C2185B', logoUrl: LOGO, disabledFeatures: [] }

/** Opt-in modules that are on (lib/companyFeatures). */
export const FEATURES = ['hourly_leave', 'site_visits', 'exit_face_check']

export const GROUP_COMPANIES = ['Dalğa MMC', 'Dalğa Servis MMC', 'Mavi Körfəz Təmizlik MMC']

export const MON_FRI = 62
export const MON_SAT = 126
export const EVERY_DAY = 127

export const POSITIONS = [
  'Satış məsləhətçisi', 'Anbardar', 'Sürücü', 'Təmizlik işçisi', 'Texnik', 'Mühafizəçi', 'Mühasib',
  'Kassir', 'Fəhlə', 'Elektrik', 'Santexnik', 'Növbə rəisi', 'Operator', 'Ofis meneceri',
  'Soyuducu avadanlıqlarının quraşdırılması və təmiri üzrə baş mütəxəssis', 'İnsan resursları üzrə mütəxəssis',
]

/** Name, head-count, hours, days, «ştat», QR mode. People are dealt out to branches by `people`. */
const BRANCHES = [
  { name: 'Baş ofis', people: 17, start: '09:00', end: '18:00', mask: MON_FRI, headcount: 18, radius: 80 },
  { name: 'Mərkəzi anbar', people: 16, start: '08:00', end: '17:00', mask: MON_SAT, headcount: 18, radius: 120 },
  { name: 'Zirvə mağazası', people: 13, start: '09:00', end: '19:00', mask: EVERY_DAY, headcount: 13, radius: 60 },
  { name: 'Mavi Körfəz şimal girişi və avtomobil dayanacağı xidmət sahəsi', people: 15, start: '07:00', end: '16:00', mask: MON_SAT, headcount: 20, radius: 250, qrless: true, fence: false },
  { name: 'Ulduz servis mərkəzi', people: 12, start: '09:00', end: '18:00', mask: MON_SAT, headcount: 12, radius: 70 },
  { name: 'Narıncı bağ', people: 14, start: '08:00', end: '17:00', mask: MON_SAT, headcount: 15, radius: 300, qrless: true, presence: 3 },
  { name: 'Regional logistika və soyuducu avadanlıqlarının təmiri mərkəzi', people: 11, start: '08:30', end: '17:30', mask: MON_FRI, headcount: 14, radius: 150 },
  { name: 'Gümüş tədbirlər zalı', people: 7, start: '10:00', end: '19:00', mask: EVERY_DAY, headcount: null, radius: 60 },
  { name: 'Körpü mənzil sahəsi', people: 4, start: '08:00', end: '17:00', mask: MON_SAT, headcount: 6, radius: 100 },
]

const BIG_A = ['Mavi', 'Yaşıl', 'Qızılı', 'Ağ', 'Bənövşəyi', 'Firuzəyi', 'Kəhrəba', 'Zeytun', 'Mərcan']
const BIG_B = ['anbar', 'mağaza', 'emalatxana', 'park sahəsi', 'dayanacaq', 'servis məntəqəsi', 'istehsalat sexi', 'ofis']

/** Head-counts for `size`: 'normal' ≈ 109 people / 9 branches, 'large' ≈ 920 / 80. */
function branchPlan(size) {
  if (size !== 'large') return BRANCHES
  const extra = []
  for (const a of BIG_A) for (const b of BIG_B) extra.push(`${a} ${b}`)
  return [
    ...BRANCHES,
    ...extra.slice(0, 71).map((name, i) => ({
      name, people: 9 + (i % 6), start: '08:00', end: '17:00', mask: i % 3 ? MON_SAT : MON_FRI,
      headcount: 12 + (i % 4), radius: 60 + (i % 5) * 40,
    })),
  ]
}

/** The AdminLocation rows, plus `people` (how many work there) which the API answer drops. */
export function buildLocations(size) {
  return branchPlan(size).map((b, i) => ({
    id: guid(`branch:${b.name}`),
    name: b.name,
    geofenceMovedAtUtc: i === 3 ? '2026-12-11T09:20:00Z' : null,
    geofenceMovedMeters: i === 3 ? 140 : null,
    // Scattered over the city, but on dry land: the map is a flat tile, only the distances matter.
    latitude: Number((40.372 + rand(`lat:${b.name}`) * 0.065).toFixed(6)),
    longitude: Number((49.812 + rand(`lng:${b.name}`) * 0.125).toFixed(6)),
    radiusMeters: b.radius,
    shiftStart: b.start,
    shiftEnd: b.end,
    lateThresholdMinutes: 10,
    isActive: true,
    workDaysMask: b.mask,
    qrlessCheckIn: b.qrless === true,
    requireGeofence: b.fence !== false,
    headcount: b.headcount,
    presenceCheckEveryHours: b.presence ?? null,
    people: b.people,
  }))
}

/** One closed branch, so «Deaktiv» exists on the branches page. Nobody works there. */
export const CLOSED_BRANCH = {
  id: guid('branch:closed'), name: 'Köhnə kassa (bağlanıb)', geofenceMovedAtUtc: null, geofenceMovedMeters: null,
  latitude: 40.401, longitude: 49.845, radiusMeters: 50, shiftStart: '09:00', shiftEnd: '18:00',
  lateThresholdMinutes: 10, isActive: false, workDaysMask: MON_SAT, qrlessCheckIn: false, requireGeofence: true,
  headcount: null, presenceCheckEveryHours: null, people: 0,
}

const shift = (key, name, start, end, extra = {}) => ({
  id: guid(`shift:${key}`), key, name, locationId: null, locationName: null, shiftStart: start, shiftEnd: end,
  secondShiftStart: null, secondShiftEnd: null, isSplit: false, lateThresholdMinutes: 10, workDaysMask: MON_SAT,
  workCycleDays: null, workCycleOnDays: null, workCycleAnchor: null, isOvernight: end <= start, dayHours: {},
  isFlexible: false, flexibleNormMinutes: null, flexibleNormPeriod: 'day', ...extra,
})

/** Every kind of shift the product knows, by a short key the people builder uses. */
export function buildSchedules(locations) {
  const at = (i) => ({ locationId: locations[i]?.id ?? null, locationName: locations[i]?.name ?? null })
  return [
    shift('early', 'Səhər təmizliyi', '06:00', '10:00'),
    shift('evening', 'Axşam növbəsi', '14:00', '22:00', { workDaysMask: EVERY_DAY }),
    // Anchored on «today», so the night crew and one guard pair are on, and the other pair is off.
    shift('night', 'Gecə növbəsi', '20:00', '08:00', { workCycleDays: 4, workCycleOnDays: 2, workCycleAnchor: '2026-12-28' }),
    shift('rota', '2/2 mühafizə (A)', '08:00', '20:00', { workCycleDays: 4, workCycleOnDays: 2, workCycleAnchor: '2026-12-28' }),
    shift('rotaB', '2/2 mühafizə (B)', '08:00', '20:00', { workCycleDays: 4, workCycleOnDays: 2, workCycleAnchor: '2026-12-26' }),
    shift('split', 'Bölünmüş növbə', '07:00', '10:00', { secondShiftStart: '17:00', secondShiftEnd: '21:00', isSplit: true }),
    shift('flex', 'Sərbəst qrafik', '00:00', '23:59', { isFlexible: true, flexibleNormMinutes: 480, isOvernight: false, workDaysMask: MON_FRI }),
    shift('saturday', 'Gündüz (şənbə qısa)', '08:00', '17:00', { dayHours: { 6: { start: '09:00', end: '14:00' } }, ...at(1) }),
    shift('season', 'Regional mərkəz — mövsüm üçün uzadılmış növbə', '08:30', '19:30', { workDaysMask: MON_FRI, ...at(6) }),
  ]
}

/** Structures group branches for the permission model. The last branches stay outside any structure. */
export function buildStructures(locations) {
  const half = Math.max(1, Math.ceil(locations.length / 2))
  const rows = [
    { name: 'Şəhər filialları', from: 0, to: Math.min(4, half) },
    { name: 'Regional xidmət və logistika strukturu', from: Math.min(4, half), to: Math.max(5, locations.length - 2) },
  ]
  const structures = rows.map((s) => ({
    id: guid(`structure:${s.name}`), name: s.name, archived: false, createdAtUtc: '2026-10-19T07:30:00Z',
    locations: locations.slice(s.from, s.to).map(({ id, name, isActive }) => ({ id, name, isActive })),
  }))
  const placed = new Set(structures.flatMap((s) => s.locations.map((l) => l.id)))
  return {
    structures,
    unassigned: locations.filter((l) => !placed.has(l.id)).map(({ id, name, isActive }) => ({ id, name, isActive })),
  }
}

/** Public holidays the company entered, and one branch's own closed day. */
export function buildHolidays(locations) {
  const day = (date, description, location) => ({
    id: guid(`holiday:${date}:${description}`), date, description,
    locationId: location?.id ?? null, locationName: location?.name ?? null,
  })
  return [
    day('2026-11-09', 'Dövlət Bayrağı Günü'),
    day('2026-12-18', 'Zalda təmir işləri', locations[7] ?? locations[0]),
    day('2026-12-31', 'Dünya Azərbaycanlılarının Həmrəyliyi Günü'),
    day('2027-01-01', 'Yeni il'),
    day('2027-01-02', 'Yeni il'),
    day('2027-01-20', '20 Yanvar'),
    day('2027-03-08', 'Qadınlar Günü'),
  ]
}

export const isWorkday = (mask, dow) => (mask & (1 << dow)) !== 0
export const metresAway = (name, lat, lng, max) => {
  // About `max` metres in a random direction: 1° of latitude ≈ 111 km.
  const angle = rand(`angle:${name}`) * Math.PI * 2
  const r = (randInt(`metres:${name}`, 5, max) / 111_000)
  return { latitude: Number((lat + Math.sin(angle) * r).toFixed(6)), longitude: Number((lng + Math.cos(angle) * r * 1.3).toFixed(6)) }
}
