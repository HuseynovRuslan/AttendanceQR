import { bakuIso, minutesAgo } from '../clock.mjs'
import { POSITIONS } from './company.mjs'
import { chance, guid, pick, rand, randInt } from './random.mjs'

/**
 * The invented staff. Nobody here exists: names are combinations of common first names and surnames, with the
 * well-known combinations left out. Phone numbers are nine digits of zeros and a counter. No e-mail addresses.
 */

const MEN = ['Orxan', 'Elvin', 'Murad', 'Tural', 'Nicat', 'Kamran', 'Elnur', 'Ramin', 'Anar', 'Rüfət', 'Emil', 'İlqar', 'Səbahəddin', 'Azər', 'Yunis', 'Rasim', 'Şahin', 'Əkrəm', 'Zaur', 'İbrahim', 'Cavid', 'Natiq']
const WOMEN = ['Aynur', 'Günel', 'Sevinc', 'Nigar', 'Aysel', 'Lalə', 'Könül', 'Xəyalə', 'Samirə', 'Ülviyyə', 'Fidan', 'Nərmin', 'Təranə', 'Zümrüd', 'İradə', 'Şəbnəm']
const SURNAMES = ['Abbasov', 'Ağayev', 'Cəfərov', 'Dadaşov', 'Fərəcov', 'Həsənov', 'İsgəndərov', 'Kazımov', 'Mirzəyev', 'Novruzov', 'Orucov', 'Rəhimov', 'Rüstəmov', 'Sadıqov', 'Səmədov', 'Vəliyev', 'Yusifov', 'Zamanov', 'Zeynalov', 'Əhmədov', 'Göyüşov', 'Çobanov', 'Quliyev', 'İmanov', 'Şükürov', 'Ələkbərov', 'Bünyadov', 'Ramazanov']
const FATHERS = ['Əli', 'Vaqif', 'Rövşən', 'Tofiq', 'Nazim', 'Sabir', 'Arif', 'Yaşar', 'Məmməd', 'Fikrət', 'Oqtay', 'İsa', 'Kərim', 'Qurban']

/** Names long enough to break a careless layout, each at a fixed desk («branch:seat»). */
const LONG_NAMES = {
  '0:11': ['Məhəmmədhüseyn', 'Abdulrəhimbəyov-Şirvanlı'],
  '1:14': ['Nəzakətxanım', 'Mirzəməmmədova-Abdullazadə'],
  '3:7': ['Abdulrəhmanağa', 'Seyidməmmədzadə'],
  '6:3': ['Gülnarəxanım', 'Hacıməhəmmədova-İsmayılbəyli'],
}

/** Fixed people the harness signs in as. */
export const ADMIN_ID = guid('person:0:0')
export const MANAGER_ID = guid('person:1:0')
export const TIMEKEEPER_ID = guid('person:3:0')
export const WORKER_ID = guid('person:0:1')

/** Which named shift a desk is on; everybody else follows the branch's hours. */
const SHIFT_OF_SEAT = {
  '0:3': 'flex', '0:4': 'flex', '0:5': 'flex',
  '1:2': 'evening', '1:3': 'evening', '1:4': 'night', '1:5': 'night', '1:12': 'saturday', '1:15': 'saturday',
  '2:1': 'evening', '2:2': 'evening', '2:9': 'rotaB',
  '3:1': 'early', '3:2': 'early', '3:3': 'early', '3:4': 'early', '3:5': 'split', '3:6': 'split',
  '5:1': 'rota', '5:2': 'rota', '5:3': 'rotaB', '5:4': 'early', '5:5': 'early',
  '6:1': 'season', '6:2': 'season', '6:3': 'season',
  '7:1': 'evening', '8:1': 'night', '8:2': 'rotaB',
}

const MANAGER_SEATS = new Set(['1:0', '2:0', '5:0', '6:0'])
const NEW_SEATS = new Set(['3:10', '3:11', '3:12', '5:6', '5:7'])

/** Which branches each manager runs (indexes into the branch list). */
const MANAGES = { '1:0': [1, 3], '2:0': [2, 7], '5:0': [5, 8], '6:0': [6] }

const POSITION_OF_BRANCH = [
  ['Mühasib', 'Ofis meneceri', 'İnsan resursları üzrə mütəxəssis', 'Operator'],
  ['Anbardar', 'Fəhlə', 'Sürücü', 'Növbə rəisi'],
  ['Satış məsləhətçisi', 'Kassir'],
  ['Təmizlik işçisi', 'Mühafizəçi', 'Fəhlə'],
  ['Texnik', 'Elektrik', 'Santexnik'],
  ['Təmizlik işçisi', 'Mühafizəçi', 'Fəhlə'],
  ['Texnik', 'Sürücü', 'Soyuducu avadanlıqlarının quraşdırılması və təmiri üzrə baş mütəxəssis'],
  ['Operator', 'Kassir'],
  ['Fəhlə', 'Mühafizəçi'],
]

function nameFor(seat) {
  const long = LONG_NAMES[seat]
  if (long) return long
  const woman = chance(`woman:${seat}`, 0.38)
  const first = pick(`first:${seat}`, woman ? WOMEN : MEN)
  const last = pick(`last:${seat}`, SURNAMES)
  return [first, woman ? `${last}a` : last]
}

/** Everybody, active and left. Internal shape: the API answers are projections of it (see roster.mjs). */
export function buildPeople(locations, schedules) {
  const shiftByKey = new Map(schedules.map((s) => [s.key, s]))
  const people = []
  const used = new Set()

  locations.forEach((loc, b) => {
    for (let s = 0; s < loc.people; s++) {
      const seat = `${b}:${s}`
      let [firstName, lastName] = seat === '0:0' ? ['Nərmin', 'Cəfərova'] : nameFor(seat)
      // Two people of one name are real, but a screenful of them is noise: shift the surname along.
      for (let n = 1; used.has(`${firstName} ${lastName}`) && n < 40; n++) [firstName, lastName] = nameFor(`${seat}/${n}`)
      used.add(`${firstName} ${lastName}`)

      const isNew = NEW_SEATS.has(seat)
      const role = seat === '0:0' ? 'Admin' : MANAGER_SEATS.has(seat) ? 'Manager' : 'Employee'
      const shift = shiftByKey.get(SHIFT_OF_SEAT[seat]) ?? null
      const trades = POSITION_OF_BRANCH[b] ?? POSITIONS.slice(0, 13)
      const position = role === 'Admin' ? 'Ofis meneceri' : role === 'Manager' ? 'Növbə rəisi'
        : shift?.key?.startsWith('rota') || shift?.key === 'night' ? 'Mühafizəçi'
        : shift?.key === 'early' || shift?.key === 'split' ? 'Təmizlik işçisi'
        : pick(`trade:${seat}`, trades)
      const month = seat === '0:8' || seat === '2:4' ? 12 : randInt(`bm:${seat}`, 1, 12)
      const dayOfMonth = seat === '0:8' ? 28 : seat === '2:4' ? 29 : randInt(`bd:${seat}`, 1, 28)
      const hiredDaysAgo = isNew ? randInt(`hired:${seat}`, 1, 6) : randInt(`hired:${seat}`, 60, 700)

      people.push({
        id: guid(`person:${seat}`),
        seat,
        index: people.length,
        branch: b,
        firstName,
        lastName,
        fullName: `${firstName} ${lastName}`,
        fatherName: pick(`father:${seat}`, FATHERS),
        position,
        role,
        locationId: loc.id,
        locationName: loc.name,
        managedLocationIds: (MANAGES[seat] ?? []).filter((i) => locations[i]).map((i) => locations[i].id),
        shift,
        // A seven-day shop keeps going on Sunday because its people are off on different days.
        cycle: !shift && loc.workDaysMask === 127
          ? { days: 7, on: 6, anchor: `2026-12-${String(15 + (s % 7)).padStart(2, '0')}` } : null,
        ownHours: seat === '4:6' ? { start: '10:00', end: '17:00' } : null,
        phoneNumber: String(1 + people.length).padStart(9, '0'),
        birthDate: chance(`nobirth:${seat}`, 0.06) ? null
          : `${randInt(`by:${seat}`, 1966, 2005)}-${String(month).padStart(2, '0')}-${String(dayOfMonth).padStart(2, '0')}`,
        monthlySalary: chance(`nosalary:${seat}`, 0.08) ? null : 400 + 25 * randInt(`salary:${seat}`, 2, 46),
        canFieldCheckIn: ['3:7', '3:8', '3:9', '5:10', '4:7'].includes(seat) || chance(`field:${seat}`, 0.08),
        canShareDevice: seat === '3:14' || seat === '3:3' || seat === '3:4' || chance(`share:${seat}`, 0.07),
        photoExempt: seat === '4:8',
        paperEmployer: seat === '4:9' ? 'Dalğa Servis MMC' : null,
        paperSite: seat === '4:9' ? 'Servis bazası' : null,
        isActive: true,
        isNew,
        activated: !isNew || seat === '3:12',
        mustChangePin: isNew,
        pushEnabled: !isNew && rand(`push:${seat}`) > 0.22,
        hasDevice: !isNew && rand(`device:${seat}`) > 0.03,
        lastActiveAtUtc: isNew ? null : minutesAgo(randInt(`active:${seat}`, 3, 2600)),
        createdAtUtc: minutesAgo(hiredDaysAgo * 1440 + 95),
      })
    }
  })

  // «İşdən çıxanlar» — the deactivated list is a page of its own.
  const left = Array.from({ length: Math.max(2, Math.round(people.length / 16)) }, (_, i) => {
    const seat = `left:${i}`
    const loc = locations[i % locations.length]
    const [firstName, lastName] = nameFor(seat)
    return {
      id: guid(`person:${seat}`), seat, index: people.length + i, branch: i % locations.length, firstName, lastName,
      fullName: `${firstName} ${lastName}`, fatherName: pick(`father:${seat}`, FATHERS),
      position: pick(`trade:${seat}`, POSITIONS.slice(0, 13)), role: 'Employee', locationId: loc.id, locationName: loc.name,
      managedLocationIds: [], shift: null, cycle: null, ownHours: null,
      phoneNumber: String(5000 + i).padStart(9, '0'), birthDate: '1990-05-14', monthlySalary: 600,
      canFieldCheckIn: false, canShareDevice: false, photoExempt: false, paperEmployer: null, paperSite: null,
      isActive: false, isNew: false, activated: true, mustChangePin: false, pushEnabled: false, hasDevice: false,
      lastActiveAtUtc: bakuIso('2026-11-20', '17:40'), createdAtUtc: bakuIso('2026-02-03', '10:00'),
    }
  })
  return { active: people, left }
}
