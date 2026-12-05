import type { AttendanceRecord } from '../api/attendance'
import { companyDate, type DayFacts } from './att'

/**
 * Today's record as the server last told this phone, kept per person.
 *
 * With no signal the app has nothing to ask, and it used to fill that silence with a claim: the home
 * card and the scan page both read «Hələ giriş etməmisiniz» to somebody who had checked in at 07:38.
 * They believed it, scanned again, and that second tap — queued, replayed later — became their
 * CHECK-OUT at 07:44; the real exit that evening was refused. What the phone knew last is what it
 * should say, labelled with when it knew it; and when it knows nothing it must say that, not «none».
 *
 * localStorage, not IndexedDB: one small row per person, read synchronously during render. Scoped to
 * the company date, so yesterday's answer is never shown as today's.
 */

const KEY = 'attendanceqr.today.'

export interface KnownToday {
  /** Null means the server said: no scan yet today. */
  record: AttendanceRecord | null
  /** When the server said it. */
  atMs: number
}

export function rememberToday(employeeId: string | null | undefined, record: AttendanceRecord | null): void {
  if (!employeeId) return
  try {
    localStorage.setItem(KEY + employeeId, JSON.stringify({ date: companyDate(), record, atMs: Date.now() }))
  } catch {
    // Private mode or a full quota — the app still works, it just cannot remember.
  }
}

export function knownToday(employeeId: string | null | undefined): KnownToday | null {
  if (!employeeId) return null
  try {
    const raw = localStorage.getItem(KEY + employeeId)
    if (!raw) return null
    const v = JSON.parse(raw) as { date?: string; record?: AttendanceRecord | null; atMs?: number }
    if (v.date !== companyDate() || typeof v.atMs !== 'number') return null
    return { record: v.record ?? null, atMs: v.atMs }
  } catch {
    return null
  }
}

/**
 * What the night card needs, kept next to today's answer for a phone with no signal (Faza 1.1, SF-2): the person's
 * hours, whether they are on «Elastik qrafik», and the server's rows of yesterday and today — last night's open one is
 * the point. With nothing kept, a night worker's 02:00 exit queued offline read as today's ARRIVAL on Home and on the
 * scan screen, and «Çıxış et» under it invited the second tap.
 *
 * Not scoped to today the way knownToday is: at 02:00 the night that matters is filed under yesterday. Each row
 * carries its own date, and the night rules judge it against the moment they are asked about (lib/att, dayRules).
 */
const FACTS_KEY = 'attendanceqr.dayFacts.'

interface StoredFacts {
  shiftStart?: string | null
  shiftEnd?: string | null
  isFlexible?: boolean
  records: AttendanceRecord[]
}

function readFacts(employeeId: string): StoredFacts | null {
  try {
    const raw = localStorage.getItem(FACTS_KEY + employeeId)
    if (!raw) return null
    const v = JSON.parse(raw) as Partial<StoredFacts> | null
    if (!v || typeof v !== 'object') return null
    return { ...v, records: Array.isArray(v.records) ? v.records : [] }
  } catch {
    return null
  }
}

function writeFacts(employeeId: string, facts: StoredFacts): void {
  try {
    // Only what a night can be judged by: yesterday's rows and today's. The history is years long; this stays tiny.
    const yesterday = companyDate(new Date(Date.now() - 86_400_000))
    const records = facts.records.filter((r) => typeof r.attendanceDate === 'string' && r.attendanceDate >= yesterday)
    localStorage.setItem(FACTS_KEY + employeeId, JSON.stringify({ ...facts, records }))
  } catch {
    // Private mode or a full quota — the phone just cannot remember.
  }
}

/** Two rows are the same stretch: the same record id, or — for a row without a real one — the same day and arrival. */
function sameRow(a: AttendanceRecord, b: AttendanceRecord): boolean {
  const real = (id: string | undefined) => !!id && !/^0{8}-0{4}-0{4}-0{4}-0{12}$/.test(id)
  if (real(a.recordId) && real(b.recordId)) return a.recordId === b.recordId
  return a.attendanceDate === b.attendanceDate && a.checkInAtUtc === b.checkInAtUtc
}

/** The person's hours, from their profile. */
export function rememberShift(
  employeeId: string | null | undefined,
  shift: { shiftStart?: string | null; shiftEnd?: string | null; isFlexible?: boolean },
): void {
  if (!employeeId) return
  const kept = readFacts(employeeId)
  writeFacts(employeeId, {
    records: kept?.records ?? [],
    shiftStart: shift.shiftStart ?? null,
    shiftEnd: shift.shiftEnd ?? null,
    isFlexible: shift.isFlexible === true,
  })
}

/**
 * Rows the server sent. `all` — the whole history (/me): what the phone kept is replaced by it. `merge` — one answer
 * (/me/today, which may be last night's row): it takes the place of the same stretch, or joins the rest.
 */
export function rememberRecords(
  employeeId: string | null | undefined,
  rows: readonly AttendanceRecord[],
  how: 'all' | 'merge',
): void {
  if (!employeeId) return
  const kept = readFacts(employeeId) ?? { records: [] }
  const records = how === 'all'
    ? [...rows]
    : [...kept.records.filter((r) => !rows.some((n) => sameRow(r, n))), ...rows]
  writeFacts(employeeId, { ...kept, records })
}

/**
 * A check-out the server has just confirmed: the kept row it closed is closed on the phone too. Without it the night
 * a scan has just ended would still read as open the next time there is no signal.
 */
export function rememberCheckOut(
  employeeId: string | null | undefined,
  out: { recordId?: string; checkInAtUtc?: string; checkOutAtUtc?: string },
): void {
  if (!employeeId || !out.checkOutAtUtc) return
  const kept = readFacts(employeeId)
  if (!kept) return
  const outAt = Date.parse(out.checkOutAtUtc)
  const open = kept.records.filter((r) => !r.checkOutAtUtc && r.checkInAtUtc)
  // By the record or its arrival, when the answer names them. An «AlreadyRecorded» answer gives only the time it was
  // recorded at: then the stretch it closed is the latest one begun before it.
  const target = out.recordId || out.checkInAtUtc
    ? open.find((r) => (!!out.recordId && r.recordId === out.recordId) || (!!out.checkInAtUtc && r.checkInAtUtc === out.checkInAtUtc))
    : open
      .filter((r) => Date.parse(r.checkInAtUtc!) < outAt)
      .sort((a, b) => Date.parse(b.checkInAtUtc!) - Date.parse(a.checkInAtUtc!))[0]
  if (!target) return
  writeFacts(employeeId, {
    ...kept,
    // Closed, it is no longer a stretch the server carries over (N2).
    records: kept.records.map((r) => (r === target ? { ...r, checkOutAtUtc: out.checkOutAtUtc ?? null, carriedOver: false } : r)),
  })
}

/** What the phone kept of this person's days, or null when it kept nothing. */
export function knownDayFacts(employeeId: string | null | undefined): DayFacts | null {
  if (!employeeId) return null
  return readFacts(employeeId)
}
