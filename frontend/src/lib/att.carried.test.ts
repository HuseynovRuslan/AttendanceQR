import { describe, expect, it, vi, afterEach } from 'vitest'
import type { AttendanceRecord } from '../api/attendance'
import { dayRules, todayState, type DayFacts } from './att'

/**
 * Last night's stretch, carried over by /me/today (Faza 1.1, N2).
 *
 * New contract: when today has no row of its own and the previous company day's stretch is still open and a scan now
 * would close it (a fixed overnight shift before noon; a flexible session open up to sixteen hours), /me/today returns
 * THAT row — its own date, no check-out, `carriedOver: true`. The server's word, and it knows the night's real shift,
 * a cover included. The phone may read it hours later from its memory, so the rule is asked again at the moment read.
 */
const NIGHT_IN = '2026-12-04T18:00:00.000Z' // 22:00 on the 4th in Baku
const carried = { recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: NIGHT_IN, checkOutAtUtc: null, carriedOver: true } as AttendanceRecord
const facts = (more: Partial<DayFacts> = {}): DayFacts => ({ shiftStart: '09:00', shiftEnd: '18:00', isFlexible: false, records: [carried], ...more })
const baku = (iso: string) => new Date(iso)

afterEach(() => vi.useRealTimers())

describe('a stretch the server carried over', () => {
  it('is last night — even for somebody whose own hours are a day shift: the server knows the night was a cover', () => {
    expect(dayRules(facts()).nightAt(baku('2026-12-05T02:00:00Z'))).toEqual({ kind: 'night', checkIn: NIGHT_IN }) // 06:00
  })

  it('stops at noon for a fixed shift, as the server does — an answer kept since the morning is asked again', () => {
    expect(dayRules(facts()).nightAt(baku('2026-12-05T07:59:00Z'))).not.toBeNull() // 11:59
    expect(dayRules(facts()).nightAt(baku('2026-12-05T08:00:00Z'))).toBeNull() // 12:00
  })

  it('is never the night before last', () => {
    expect(dayRules(facts()).nightAt(baku('2026-12-06T02:00:00Z'))).toBeNull()
  })

  it('«Elastik qrafik»: a session, with no noon — up to sixteen hours', () => {
    const flexible = dayRules(facts({ isFlexible: true, shiftStart: null, shiftEnd: null }))
    expect(flexible.nightAt(baku('2026-12-05T09:00:00Z'))).toEqual({ kind: 'night', checkIn: NIGHT_IN, flexible: true }) // 13:00, 15 h
    expect(flexible.nightAt(baku('2026-12-05T10:30:00Z'))).toBeNull() // 16.5 h
  })

  it('goes once today has a row of its own, and is nothing before the arrival it began with', () => {
    const today = { recordId: 'r2', attendanceDate: '2026-12-05', checkInAtUtc: '2026-12-05T03:00:00Z', checkOutAtUtc: null } as AttendanceRecord
    expect(dayRules(facts({ records: [carried, today] })).nightAt(baku('2026-12-05T04:00:00Z'))).toBeNull()
    expect(dayRules(facts()).nightAt(baku('2026-12-04T17:00:00Z'))).toBeNull()
  })

  it('a row the server did not carry is judged by the person\'s own hours, as before — the control', () => {
    const plain = { ...carried, carriedOver: false }
    expect(dayRules(facts({ records: [plain] })).nightAt(baku('2026-12-05T02:00:00Z'))).toBeNull()
    expect(dayRules(facts({ records: [plain], shiftStart: '22:00', shiftEnd: '06:00' })).nightAt(baku('2026-12-05T02:00:00Z')))
      .toEqual({ kind: 'night', checkIn: NIGHT_IN })
  })

  it("is not today's row on the home card — it is read as last night", () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(baku('2026-12-05T02:00:00Z'))
    expect(todayState([], { ...carried, attendanceDate: '2026-12-05' })).toEqual({ kind: 'none' })
  })
})
