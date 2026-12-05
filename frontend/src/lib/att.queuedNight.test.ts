import { describe, expect, it } from 'vitest'
import type { AttendanceRecord } from '../api/attendance'
import { dayRules, withPendingScans, type DayFacts, type PendingScan } from './att'

/**
 * Last night's arrival, still on the phone after midnight (Faza 1.1, SF-3).
 *
 * Shift 22:00–06:00. The 22:00 arrival was taken with no signal; the app is opened online at 02:30, and Home's requests
 * answer before the drain has sent it. The server knows no night, and the queued tap was dropped as yesterday's:
 * «Bu gün · Giriş et · Hələ giriş etməmisiniz», the scanner opened by itself, and the tap made there — sent after the
 * arrival — closed the night at 02:30.
 */
const ARRIVAL = '2026-12-04T18:00:00.000Z' // 22:00 on the 4th in Baku
const AT_0230 = new Date('2026-12-04T22:30:00Z') // 02:30 on the 5th
const tap = (iso: string, more: Partial<PendingScan> = {}): PendingScan => ({ clientTimestampUtc: iso, ...more })
const nightShift = (more: Partial<DayFacts> = {}): DayFacts => ({ shiftStart: '22:00', shiftEnd: '06:00', isFlexible: false, records: [], ...more })
const row = (p: Partial<AttendanceRecord>) => ({ recordId: 'r', attendanceDate: '2026-12-04', checkInAtUtc: null, checkOutAtUtc: null, ...p }) as AttendanceRecord

describe("yesterday's arrival kept on the phone is last night's open shift", () => {
  it('for an overnight shift before noon — and says it is still on the phone', () => {
    expect(dayRules(nightShift(), [tap(ARRIVAL)]).nightAt(AT_0230))
      .toEqual({ kind: 'night', checkIn: ARRIVAL, pending: true })
  })

  it('its exit, kept on the phone too, finishes it — waiting to be sent', () => {
    const exit = '2026-12-05T02:00:00.000Z' // 06:00
    const queued = [tap(ARRIVAL), tap(exit)]
    expect(withPendingScans({ kind: 'none' }, queued, '2026-12-05', dayRules(nightShift(), queued)))
      .toEqual({ kind: 'done', checkIn: ARRIVAL, checkOut: exit, pending: true, night: true })
  })

  it("yesterday's morning exit belongs to the night before: the evening arrival is still the one open", () => {
    const morning = '2026-12-04T02:10:00.000Z' // 06:10 on the 4th
    expect(dayRules(nightShift(), [tap(morning), tap(ARRIVAL)]).nightAt(AT_0230))
      .toEqual({ kind: 'night', checkIn: ARRIVAL, pending: true })
  })

  it('«Elastik qrafik»: all of yesterday on the phone — in 09:00, out 17:00, in 22:00 — the 22:00 session is last night (review NIT 1)', () => {
    const flexible = nightShift({ isFlexible: true, shiftStart: null, shiftEnd: null })
    const queued = [tap('2026-12-04T05:00:00.000Z'), tap('2026-12-04T13:00:00.000Z'), tap(ARRIVAL)]
    expect(dayRules(flexible, queued).nightAt(AT_0230)).toEqual({ kind: 'night', checkIn: ARRIVAL, pending: true, flexible: true })
  })

  it('«Elastik qrafik»: a session, within its sixteen hours', () => {
    const flexible = nightShift({ isFlexible: true, shiftStart: null, shiftEnd: null })
    expect(dayRules(flexible, [tap(ARRIVAL)]).nightAt(AT_0230))
      .toEqual({ kind: 'night', checkIn: ARRIVAL, pending: true, flexible: true })
    expect(dayRules(flexible, [tap(ARRIVAL)]).nightAt(new Date('2026-12-05T10:30:00Z'))).toBeNull() // 16.5 h
  })
})

describe('what it does not make of a queued tap', () => {
  it('nothing after noon for a fixed shift — the server has stopped closing last night by then', () => {
    expect(dayRules(nightShift(), [tap(ARRIVAL)]).nightAt(new Date('2026-12-05T08:00:00Z'))).toBeNull()
  })

  it("nothing for a day shift: yesterday's tap is yesterday's", () => {
    expect(dayRules(nightShift({ shiftStart: '09:00', shiftEnd: '18:00' }), [tap(ARRIVAL)]).nightAt(AT_0230)).toBeNull()
  })

  it('nothing for a tap earlier than what the server already holds', () => {
    const later = row({ checkInAtUtc: '2026-12-04T18:30:00.000Z', checkOutAtUtc: '2026-12-04T19:00:00.000Z' })
    expect(dayRules(nightShift({ records: [later] }), [tap(ARRIVAL)]).nightAt(AT_0230)).toBeNull()
  })

  it("nothing once today has a row of its own", () => {
    const today = row({ attendanceDate: '2026-12-05', checkInAtUtc: '2026-12-04T21:00:00.000Z' })
    expect(dayRules(nightShift({ records: [today] }), [tap(ARRIVAL)]).nightAt(AT_0230)).toBeNull()
  })

  it('nothing when the evening on the phone already ended', () => {
    const late = '2026-12-04T19:30:00.000Z' // 23:30, with its «bəli»
    expect(dayRules(nightShift(), [tap(ARRIVAL), tap(late, { confirmEarlyCheckOut: true })]).nightAt(AT_0230)).toBeNull()
  })

  it('the server\'s own open night still comes first, not pending', () => {
    const open = row({ checkInAtUtc: '2026-12-04T17:55:00.000Z' })
    expect(dayRules(nightShift({ records: [open] }), [tap(ARRIVAL)]).nightAt(AT_0230))
      .toEqual({ kind: 'night', checkIn: '2026-12-04T17:55:00.000Z' })
  })
})
