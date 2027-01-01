/**
 * The one «now» of the whole harness: Monday 28.12.2026, 10:42 in Baku. Every mock record and the
 * browser's own clock are built from it, so a picture taken today and one taken next month are the same.
 *
 * Never call `new Date()` without an argument, or `Date.now()`, anywhere under visual/mock.
 */
export const NOW_ISO = '2026-12-28T06:42:00.000Z'
export const NOW_MS = Date.parse(NOW_ISO)

/** The company's day, "yyyy-MM-dd". */
export const TODAY = '2026-12-28'
/** Baku has no summer time: always UTC+4. */
const BAKU_OFFSET_MS = 4 * 3_600_000

const pad = (n) => String(n).padStart(2, '0')

/** ('2026-12-28', '08:54') → the UTC instant, ISO. `seconds` keeps times from looking typed in. */
export function bakuIso(day, time, seconds = 0) {
  const [h, m] = time.split(':').map(Number)
  const [y, mo, d] = day.split('-').map(Number)
  return new Date(Date.UTC(y, mo - 1, d, h, m, seconds) - BAKU_OFFSET_MS).toISOString()
}

/** The Baku day an instant falls on. */
export function bakuDay(iso) {
  return new Date(Date.parse(iso) + BAKU_OFFSET_MS).toISOString().slice(0, 10)
}

/** `day` moved by n days. */
export function addDays(day, n) {
  const d = new Date(`${day}T00:00:00Z`)
  d.setUTCDate(d.getUTCDate() + n)
  return d.toISOString().slice(0, 10)
}

/** 0 = Sunday … 6 = Saturday, as Location.WorkDaysMask counts. */
export function weekday(day) {
  return new Date(`${day}T00:00:00Z`).getUTCDay()
}

export function daysBetween(from, to) {
  return Math.round((Date.parse(`${to}T00:00:00Z`) - Date.parse(`${from}T00:00:00Z`)) / 86_400_000)
}

/** Every day from `from` to `to`, both included. */
export function eachDay(from, to) {
  const out = []
  for (let d = from; d <= to && out.length < 400; d = addDays(d, 1)) out.push(d)
  return out
}

export const minutesOf = (time) => {
  const [h, m] = time.split(':').map(Number)
  return h * 60 + m
}

/** 545 → "09:05"; past midnight wraps. */
export const timeOf = (minutes) => {
  const m = ((Math.round(minutes) % 1440) + 1440) % 1440
  return `${pad(Math.floor(m / 60))}:${pad(m % 60)}`
}

/** An instant `n` minutes before «now». */
export const minutesAgo = (n) => new Date(NOW_MS - n * 60_000).toISOString()
