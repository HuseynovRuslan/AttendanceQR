import type { EmploymentState, HrGap, PriorService, PriorServiceSource, ServiceSpan } from '../api/hr'
import { fmtDate, toCompanyInputValue } from './format'

/**
 * How the HR card and list say a length of service (HR Faza 1A). The numbers are the server's — counted in the
 * company's calendar from the hire and leaving dates — and are only written out here, never worked out.
 */

/** «5 il 9 ay 15 gün» — the parts that are not zero; «0 gün» when all are. Azerbaijani keeps the noun singular after a
 *  number, so there is nothing to agree. */
export function fmtSpan(span: ServiceSpan): string {
  const parts = [
    span.years ? `${span.years} il` : null,
    span.months ? `${span.months} ay` : null,
    span.days ? `${span.days} gün` : null,
  ].filter(Boolean)
  return parts.length ? parts.join(' ') : '0 gün'
}

export function isZero(span: ServiceSpan): boolean {
  return span.years === 0 && span.months === 0 && span.days === 0
}

/** Prior service as a value: not known, none at all, or how long. */
export function fmtPrior(prior: PriorService | null): string {
  if (!prior) return 'Məlum deyil'
  return isZero(prior) ? 'Yoxdur' : fmtSpan(prior)
}

export const PRIOR_SOURCE_LABEL: Record<PriorServiceSource, string> = {
  WorkBook: 'Əmək kitabçası',
  Emas: 'ƏMAS çıxarışı',
  OtherDocument: 'Digər sənəd',
}

export const PRIOR_SOURCES: PriorServiceSource[] = ['WorkBook', 'Emas', 'OtherDocument']

export const GAP_LABEL: Record<HrGap, string> = {
  HireDate: 'İşə qəbul tarixi yoxdur',
  Dates: 'Tarixlər ziddiyyətlidir',
  PriorService: 'Əvvəlki staj məlum deyil',
}

/** The state a row or the card names — Working is the ordinary case and says nothing. */
export const STATE_LABEL: Partial<Record<EmploymentState, string>> = {
  NotStarted: 'Hələ başlamayıb',
  Left: 'İşdən çıxıb',
}

/**
 * «6-cı» — an ordinal as Azerbaijani writes it after a figure. The suffix follows the vowel of the number's last word:
 * bir/iki/beş/yeddi/səkkiz → -ci, üç/dörd → -cü, altı → -cı, doqquz → -cu; a round ten by its tens' word (on → -cu,
 * iyirmi → -ci, otuz → -cu, qırx → -cı, əlli → -ci, altmış → -cı, yetmiş → -ci, səksən → -ci, doxsan → -cı); yüz → -cü,
 * min → -ci.
 */
export function ordinalAz(n: number): string {
  const units = ['cı', 'ci', 'ci', 'cü', 'cü', 'ci', 'cı', 'ci', 'ci', 'cu']
  const tens = ['', 'cu', 'ci', 'cu', 'cı', 'ci', 'cı', 'ci', 'ci', 'cı']
  const abs = Math.abs(Math.trunc(n))
  let suffix: string
  if (abs === 0) suffix = units[0]!
  else if (abs % 10 !== 0) suffix = units[abs % 10]!
  else if (abs % 100 !== 0) suffix = tens[(abs / 10) % 10]!
  else if (abs % 1000 !== 0) suffix = 'cü'
  else suffix = 'ci'
  return `${n}-${suffix}`
}

/** «15.03.2026 – 14.03.2027». */
export function fmtRange(start: string, end: string): string {
  return `${fmtDate(start)} – ${fmtDate(end)}`
}

/**
 * An instant → «DD.MM.YYYY HH:mm» in the company's time, composed from its parts: Chrome has no Azerbaijani numeric
 * date pattern and Intl would print «2026-12-28 20:30» there (Node prints it right, so a unit test never sees it).
 */
export function fmtStamp(iso: string): string {
  const wall = toCompanyInputValue(iso) // "YYYY-MM-DDTHH:mm"
  return `${wall.slice(8, 10)}.${wall.slice(5, 7)}.${wall.slice(0, 4)} ${wall.slice(11, 16)}`
}

/** «DD.MM.YYYY» of an instant, in the company's time. */
export function fmtStampDate(iso: string): string {
  return fmtStamp(iso).slice(0, 10)
}

/** What the form sends: whole numbers in range, or the reason they are not. */
export function priorFormError(years: string, months: string, days: string, maxYears: number): string | null {
  const whole = (v: string) => /^\d{1,3}$/.test(v.trim())
  if (![years, months, days].every(whole)) return 'İl, ay və günü tam rəqəmlə yazın'
  const [y, m, d] = [years, months, days].map((v) => Number(v.trim()))
  if (y! > maxYears) return `İl ${maxYears}-dan çox ola bilməz`
  if (m! > 11) return 'Ay 0–11 arasında olmalıdır — 12 ay bir ildir'
  if (d! > 30) return 'Gün 0–30 arasında olmalıdır'
  return null
}
