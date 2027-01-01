import { bakuIso, eachDay, TODAY, weekday } from '../clock.mjs'
import { chance, pick, randInt } from './random.mjs'
import { metresAway } from './company.mjs'

/** «Problemlər» — refused scans per day, with a position where the server keeps one. */

const REASONS = [
  ['OutsideRadius', 'Scan'], ['OutsideRadius', 'Scan'], ['OutsideRadius', 'Scan'], ['OutsideFenceAllowed', 'Scan'], ['GpsPermissionDenied', 'Device'],
  ['GpsTimeout', 'Device'], ['GpsInaccurate', 'Device'], ['DeviceMismatch', 'Scan'], ['DeviceBindLimit', 'Scan'], ['TokenExpired', 'Scan'],
  ['TooSoonToCheckOut', 'CheckOut'], ['CameraDenied', 'Device'], ['NetworkError', 'Device'], ['OfflineRejected', 'Scan'], ['SharedDeviceNotAllowed', 'Scan'],
  ['AlreadyCompleted', 'Scan'],
]

export function problems(people, locations, from, to) {
  const byId = new Map(locations.map((l) => [l.id, l]))
  const rows = []
  for (const day of eachDay(from, to > TODAY ? TODAY : to)) {
    for (const p of people) {
      const name = `problem:${p.seat}:${day}`
      const p0 = day === TODAY ? 0.11 : 0.045
      if (weekday(day) === 0 || !chance(name, p0)) continue
      const [reason, action] = pick(`${name}:why`, REASONS)
      const loc = byId.get(p.locationId)
      const metres = loc.radiusMeters + randInt(`${name}:far`, 15, 900)
      const at = metresAway(name, loc.latitude, loc.longitude, metres)
      rows.push({
        atUtc: bakuIso(day, `0${randInt(`${name}:h`, 6, 9)}:${randInt(`${name}:m`, 10, 59)}`, randInt(`${name}:s`, 0, 59)),
        employeeId: p.id, employeeName: p.fullName, locationName: p.locationName, action, reason,
        detail: reason === 'OutsideRadius' || reason === 'OutsideFenceAllowed' ? `${at.latitude},${at.longitude},${metres}`
          : reason === 'GpsInaccurate' ? String(randInt(`${name}:acc`, 180, 1400)) : reason === 'OfflineRejected' ? day : null,
      })
    }
  }
  rows.sort((a, b) => (a.atUtc < b.atUtc ? 1 : -1))
  const counts = new Map()
  for (const r of rows) counts.set(r.reason, (counts.get(r.reason) ?? 0) + 1)
  const hit = new Set(rows.filter((r) => r.reason === 'OutsideRadius' || r.reason === 'OutsideFenceAllowed').map((r) => r.locationName))
  return {
    from, to, rejectedCount: rows.length, successCount: Math.round(people.length * 0.8 * eachDay(from, to).length),
    summary: [...counts].map(([reason, count]) => ({ reason, count })).sort((a, b) => b.count - a.count), rows,
    geofences: locations.filter((l) => hit.has(l.name)).map((l) => ({ locationName: l.name, latitude: l.latitude, longitude: l.longitude, radiusMeters: l.radiusMeters })),
  }
}
