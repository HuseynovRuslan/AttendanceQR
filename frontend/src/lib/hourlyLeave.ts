import type { HourlyLeaveStatus } from '../api/hourlyLeave'
import { COMPANY_TZ } from './format'

/**
 * The pure parts of hourly leave («saatlıq icazə») the screens share: how long an interval is, how it reads, what a
 * server refusal means in words. The server decides every rule again; these only let the form say it first.
 */

export const MIN_MINUTES = 15
export const MAX_MINUTES = 12 * 60

/** Minutes from "HH:mm" to "HH:mm"; an end at or before the start crosses midnight. Null when either is not a time. */
export function minutesBetween(from: string, to: string): number | null {
  const a = toMinutes(from)
  const b = toMinutes(to)
  if (a === null || b === null || a === b) return null
  return b > a ? b - a : b + 24 * 60 - a
}

function toMinutes(t: string): number | null {
  const m = /^([01]\d|2[0-3]):([0-5]\d)$/.exec(t.trim())
  return m ? Number(m[1]) * 60 + Number(m[2]) : null
}

/** «2 saat 30 dəq», «45 dəq», «3 saat». */
export function durationLabel(minutes: number): string {
  const h = Math.floor(minutes / 60)
  const m = minutes % 60
  if (h === 0) return `${m} dəq`
  return m === 0 ? `${h} saat` : `${h} saat ${m} dəq`
}

/**
 * What an unpaid leave costs, said the way payroll counts it (AttendanceCalculator.ApplyHourlyLeave, HourlyLeaveShare):
 * only the part of the leave the employee did not spend at work is deducted, as a share of that day's own hours. Time
 * worked inside the leave is never deleted — so the leave's length is the most it can cost, not what it will.
 */
export function unpaidPayNote(minutes: number | null): string {
  const most = minutes !== null && minutes > 0 ? ` — ən çoxu ${durationLabel(minutes)}, günün öz iş saatına nisbətdə` : ' — günün öz iş saatına nisbətdə'
  return `İcazə vaxtında işçinin işləmədiyi saatlar maaşdan çıxılır${most}. Bu vaxt işləsə, işlədiyi saatlar silinmir və çıxılmır.`
}

/** What the form says before sending: null when it may be sent. */
export function formProblem(from: string, to: string, reason: string): string | null {
  const minutes = minutesBetween(from, to)
  if (minutes === null) return 'Başlanğıc və bitmə saatını seçin.'
  if (minutes < MIN_MINUTES) return `İcazə ən azı ${MIN_MINUTES} dəqiqə olmalıdır.`
  if (minutes > MAX_MINUTES) return 'Saatlıq icazə 12 saatdan uzun ola bilməz — bütöv gün üçün məzuniyyət yazılır.'
  if (reason.trim().length < 3) return 'Səbəbi yazın.'
  return null
}

const ERRORS: Record<string, string> = {
  ReasonRequired: 'Səbəbi yazın.',
  ReasonTooLong: 'Səbəb 500 simvoldan uzun ola bilməz.',
  NoteRequired: 'Səbəbi yazın.',
  NoteTooLong: 'Səbəb 500 simvoldan uzun ola bilməz.',
  TimeInvalid: 'Saatlar düzgün deyil.',
  TooShort: `İcazə ən azı ${MIN_MINUTES} dəqiqə olmalıdır.`,
  TooLong: 'Saatlıq icazə 12 saatdan uzun ola bilməz.',
  OutOfWindow: 'Bu tarix üçün müraciət etmək olmur: 7 gün geriyə və 60 gün irəliyə qədər mümkündür.',
  NotAWorkingDay: 'Seçilən gün iş günü deyil.',
  OutsideShift: 'Seçilən saatlar iş vaxtına düşmür.',
  CoversWholeShift: 'Bu, bütün iş günüdür — saatlıq icazə yox, məzuniyyət yazılmalıdır.',
  DayLeaveExists: 'Bu gün üçün artıq məzuniyyət və ya icazə yazılıb.',
  Overlaps: 'Bu saatlarda artıq başqa icazə var.',
  AlreadyDecided: 'Bu müraciət artıq həll olunub.',
  OwnLeave: 'Öz icazənizə özünüz qərar verə bilməzsiniz.',
  Forbidden: 'Bu işçi üçün icazəniz yoxdur.',
  FeatureDisabled: 'Saatlıq icazə şirkətiniz üçün aktiv deyil.',
  EmployeeNotFound: 'İşçi tapılmadı.',
  LeaveNotFound: 'Müraciət tapılmadı.',
  NotDuringImpersonation: 'Dəstək sessiyasında icazə yazmaq və icazəyə qərar vermək olmaz.',
}

/** A server refusal as a sentence. */
export function errorText(code: string | undefined | null, fallback = 'Alınmadı. Yenidən cəhd edin.'): string {
  return (code && ERRORS[code]) || fallback
}

export const STATUS_LABEL: Record<HourlyLeaveStatus, string> = {
  Pending: 'Gözləyir',
  Approved: 'Təsdiqləndi',
  Rejected: 'Rədd edildi',
  Cancelled: 'Geri götürüldü',
  Revoked: 'Ləğv edildi',
}

/** «14.12.2026» from "2026-12-14". */
export function dateLabel(iso: string): string {
  const [y, m, d] = iso.split('-')
  return d && m && y ? `${d}.${m}.${y}` : iso
}

/** A day in company time as "YYYY-MM-DD" — never the phone's own zone (a phone left on UTC+3 is a day off at 23:30). */
export function companyToday(offsetDays = 0, now: number = Date.now()): string {
  const d = new Date(now + offsetDays * 86_400_000)
  return new Intl.DateTimeFormat('en-CA', { timeZone: COMPANY_TZ, year: 'numeric', month: '2-digit', day: '2-digit' }).format(d)
}
