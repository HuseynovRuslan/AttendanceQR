import { describe, expect, it } from 'vitest'
import type { AttendanceRecord } from '../api/attendance'
import { closesLastNight, dayRules, openAfterQueuedExit, withPendingScans, type DayFacts, type PendingScan, type TodayState } from './att'

/**
 * What comes after an exit still on the phone (Faza 1.1 review, BLOCKER).
 *
 * The queued exit is judged at the moment it was tapped — right for last night. But the «done» it produced was then
 * taken as TODAY's last word for the whole company day: a night worker who tapped out at 02:00 with no signal could not
 * arrive for tonight's shift at 21:00, and an «Elastik» worker could not begin another session. The server takes both.
 */
const DAY = '2026-12-05'
const tap = (iso: string, more: Partial<PendingScan> = {}): PendingScan => ({ clientTimestampUtc: iso, ...more })
const row = (p: Partial<AttendanceRecord>) =>
  ({ recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: null, checkOutAtUtc: null, ...p }) as AttendanceRecord

describe("a fixed night shift (20:00–06:00), last night's exit on the phone", () => {
  const facts: DayFacts = { shiftStart: '20:00', shiftEnd: '06:00', isFlexible: false, records: [row({ checkInAtUtc: '2026-12-04T16:00:00.000Z' })] }
  const EXIT = '2026-12-04T22:00:00.000Z' // 02:00 on the 5th

  it("tonight's arrival, kept on the phone too, is today's open stretch — not swallowed by last night's exit", () => {
    const arrival = '2026-12-05T16:05:00.000Z' // 20:05 on the 5th
    const queued = [tap(EXIT), tap(arrival)]
    expect(withPendingScans({ kind: 'none' }, queued, DAY, dayRules(facts, queued)))
      .toEqual({ kind: 'in', checkIn: arrival, pending: true })
  })

  it('a second tap the same morning is the exit again, refused by the server: last night stays the last word', () => {
    const again = '2026-12-05T05:00:00.000Z' // 09:00 — NightScanRules.IsRepeatOfThisMorningsExit
    const queued = [tap(EXIT), tap(again)]
    expect(withPendingScans({ kind: 'none' }, queued, DAY, dayRules(facts, queued)))
      .toMatchObject({ kind: 'done', checkIn: '2026-12-04T16:00:00.000Z', checkOut: EXIT, pending: true })
  })
})

describe('«Elastik qrafik»: a session ended on the phone is not the end of the day', () => {
  const flexible: DayFacts = { isFlexible: true, records: [row({ checkInAtUtc: '2026-12-04T18:00:00.000Z' })] }

  it("last night's session closed at 06:00, a new one at 10:00 — both on the phone", () => {
    const exit = '2026-12-05T02:00:00.000Z' // 06:00
    const next = '2026-12-05T06:00:00.000Z' // 10:00
    const queued = [tap(exit), tap(next)]
    expect(withPendingScans({ kind: 'none' }, queued, DAY, dayRules(flexible, queued)))
      .toEqual({ kind: 'in', checkIn: next, pending: true })
  })

  it('a tap within five minutes of the exit is the «did it work?» the server ignores (TooSoonAfterCheckOut)', () => {
    const exit = '2026-12-05T02:00:00.000Z'
    const queued = [tap(exit), tap('2026-12-05T02:03:00.000Z')]
    expect(withPendingScans({ kind: 'none' }, queued, DAY, dayRules(flexible, queued)))
      .toMatchObject({ kind: 'done', checkOut: exit, pending: true })
  })

  it("today's sessions, one after another: in 09:00, out 12:00, in 13:00 — at work since 13:00", () => {
    const queued = [tap('2026-12-05T05:00:00.000Z'), tap('2026-12-05T08:00:00.000Z'), tap('2026-12-05T09:00:00.000Z')]
    expect(withPendingScans({ kind: 'none' }, queued, DAY, { flexible: true }))
      .toEqual({ kind: 'in', checkIn: '2026-12-05T09:00:00.000Z', pending: true })
  })

  it('a fixed day shift is over at its first exit — a third tap is refused (AlreadyCompleted), as before', () => {
    const queued = [tap('2026-12-05T05:00:00.000Z'), tap('2026-12-05T14:00:00.000Z'), tap('2026-12-05T15:00:00.000Z')]
    expect(withPendingScans({ kind: 'none' }, queued, DAY))
      .toMatchObject({ kind: 'done', checkIn: '2026-12-05T05:00:00.000Z', checkOut: '2026-12-05T14:00:00.000Z' })
  })
})

describe('whether a stretch finished on the phone leaves the day open for the next scan', () => {
  const nightDone: TodayState = { kind: 'done', checkIn: '2026-12-04T16:00:00.000Z', checkOut: '2026-12-04T22:00:00.000Z', pending: true, night: true }
  const dayDone: TodayState = { kind: 'done', checkIn: '2026-12-05T05:00:00.000Z', checkOut: '2026-12-05T14:00:00.000Z', pending: true }

  it('last night, a fixed shift: closed to a second tap before noon (the same exit, refused), open after it', () => {
    expect(openAfterQueuedExit(nightDone, false, new Date('2026-12-05T07:59:00Z'))).toBe(false) // 11:59
    expect(openAfterQueuedExit(nightDone, false, new Date('2026-12-05T08:00:00Z'))).toBe(true) // 12:00
  })

  it('«Elastik qrafik»: always open — and a fixed day of its own: never (AlreadyCompleted)', () => {
    expect(openAfterQueuedExit(dayDone, true, new Date('2026-12-05T14:01:00Z'))).toBe(true)
    expect(openAfterQueuedExit(nightDone, true, new Date('2026-12-05T02:01:00Z'))).toBe(true)
    expect(openAfterQueuedExit(dayDone, false, new Date('2026-12-05T20:00:00Z'))).toBe(false)
    // A day the SERVER finished is not the phone's to reopen.
    expect(openAfterQueuedExit({ ...dayDone, pending: false }, true)).toBe(false)
  })

  it('says last night was closed on the phone even when today has gone on since — the banner waits for that exit', () => {
    const facts: DayFacts = { shiftStart: '20:00', shiftEnd: '06:00', isFlexible: false, records: [row({ checkInAtUtc: '2026-12-04T16:00:00.000Z' })] }
    const queued = [tap('2026-12-04T22:00:00.000Z'), tap('2026-12-05T16:05:00.000Z')]
    expect(closesLastNight({ kind: 'none' }, queued, DAY, dayRules(facts, queued))).toBe(true)
    expect(closesLastNight({ kind: 'none' }, [tap('2026-12-05T16:05:00.000Z')], DAY, dayRules(facts, []))).toBe(false)
  })
})