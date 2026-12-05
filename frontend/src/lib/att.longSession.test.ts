import { describe, expect, it } from 'vitest'
import type { AttendanceRecord } from '../api/attendance'
import { flexibleSessionState, withPendingScans, type Night, type PendingScan, type TodayState } from './att'

/**
 * «Elastik qrafik»: a session past twelve hours, and a tap taken with no signal (Faza 1.1, SF-1).
 *
 * The server (FlexibleScanRules): up to twelve hours a scan closes the open session; past twelve — up to sixteen for a
 * session from an earlier day, without limit on the same day — it asks «close, or a new arrival?». An offline replay
 * cannot be asked, and it is refused (ConfirmLongSession) unless the answer travelled with it. A guard in at 18:00
 * who tapped out with no signal at 08:00 read «🌙 Gecə növbəsi · çıxış telefonda gözləyir» on Home while the replay was
 * being refused and the night stayed open; with «new» the card called the night finished where the server opens a new
 * session.
 */
const DAY = '2026-12-05'
const IN = '2026-12-04T14:00:00.000Z' // 18:00 on the 4th in Baku
const EXIT = '2026-12-05T04:00:00.000Z' // 08:00 on the 5th — fourteen hours in
const rec = (p: Partial<AttendanceRecord>): AttendanceRecord =>
  ({ attendanceDate: '2026-12-04', checkInAtUtc: null, checkOutAtUtc: null, ...p }) as AttendanceRecord
const sessionOf = (records: AttendanceRecord[]) => (at: Date): Night | null => {
  const s = flexibleSessionState(records, at)
  return s && { ...s, flexible: true }
}
const guard = { nightAt: sessionOf([rec({ checkInAtUtc: IN })]), flexible: true }
const tap = (iso: string, more: Partial<PendingScan> = {}): PendingScan => ({ clientTimestampUtc: iso, ...more })

describe('a flexible night past twelve hours, its exit taken with no signal', () => {
  it('with no answer the replay will be refused: the night card stays, nothing is called finished', () => {
    expect(withPendingScans({ kind: 'none' }, [tap(EXIT)], DAY, guard)).toEqual({ kind: 'none' })
  })

  it('answered «close» before it was queued: the night is finished, waiting on the phone', () => {
    expect(withPendingScans({ kind: 'none' }, [tap(EXIT, { longSession: 'close' })], DAY, guard))
      .toEqual({ kind: 'done', checkIn: IN, checkOut: EXIT, pending: true, night: true })
  })

  it('answered «new»: the night is left open for the admin, and the tap is today\'s arrival', () => {
    expect(withPendingScans({ kind: 'none' }, [tap(EXIT, { longSession: 'new' })], DAY, guard))
      .toEqual({ kind: 'in', checkIn: EXIT, pending: true })
  })

  it('«new», then an exit that evening: today\'s session finished on the phone — the night is not closed by it', () => {
    const evening = '2026-12-05T13:00:00.000Z' // 17:00
    expect(withPendingScans({ kind: 'none' }, [tap(EXIT, { longSession: 'new' }), tap(evening)], DAY, guard))
      .toEqual({ kind: 'done', checkIn: EXIT, checkOut: evening, pending: true })
  })

  it('a tap nobody answered for, then one that was: the answered one closes the night', () => {
    const answered = '2026-12-05T04:10:00.000Z'
    expect(withPendingScans({ kind: 'none' }, [tap(EXIT), tap(answered, { longSession: 'close' })], DAY, guard))
      .toEqual({ kind: 'done', checkIn: IN, checkOut: answered, pending: true, night: true })
  })

  it('up to twelve hours no answer is needed — 22:00 to 06:00 is closed as it always was', () => {
    const in22 = '2026-12-04T18:00:00.000Z'
    const six = '2026-12-05T02:00:00.000Z'
    expect(withPendingScans({ kind: 'none' }, [tap(six)], DAY, { nightAt: sessionOf([rec({ checkInAtUtc: in22 })]), flexible: true }))
      .toEqual({ kind: 'done', checkIn: in22, checkOut: six, pending: true, night: true })
  })

  it('a fixed night shift has no twelve hours: its long night is closed without any answer', () => {
    const fixedNight = (at: Date): Night | null => flexibleSessionState([rec({ checkInAtUtc: IN })], at)
    expect(withPendingScans({ kind: 'none' }, [tap(EXIT)], DAY, { nightAt: fixedNight }))
      .toEqual({ kind: 'done', checkIn: IN, checkOut: EXIT, pending: true, night: true })
  })
})

describe("today's own flexible session past twelve hours", () => {
  // In at 06:00, out with no signal at 19:30. The server asks; the same day cannot take «new» (ForgottenCheckOutToday).
  const server: TodayState = { kind: 'in', checkIn: '2026-12-05T02:00:00.000Z' }
  const late = '2026-12-05T15:30:00.000Z' // 19:30 — thirteen and a half hours in

  it('no answer: still at work on the card', () => {
    expect(withPendingScans(server, [tap(late)], DAY, { flexible: true })).toEqual(server)
  })

  it('«close»: finished, waiting on the phone', () => {
    expect(withPendingScans(server, [tap(late, { longSession: 'close' })], DAY, { flexible: true }))
      .toEqual({ kind: 'done', checkIn: server.kind === 'in' ? server.checkIn : '', checkOut: late, pending: true })
  })

  it('«new» is refused on the same day: still at work', () => {
    expect(withPendingScans(server, [tap(late, { longSession: 'new' })], DAY, { flexible: true })).toEqual(server)
  })

  it('a fixed shift is closed by the same tap — its rules have no twelve hours', () => {
    expect(withPendingScans(server, [tap(late)], DAY).kind).toBe('done')
  })
})
