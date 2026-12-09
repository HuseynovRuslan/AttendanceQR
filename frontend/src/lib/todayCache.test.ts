import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { AttendanceRecord } from '../api/attendance'
import { knownDayFacts, knownToday, rememberCheckOut, rememberRecords, rememberShift, rememberToday } from './todayCache'

/**
 * What the phone says about today when it cannot ask.
 *
 * Reported from the field: with no signal the card read «Hələ giriş etməmisiniz» to people who had
 * checked in at 07:38; they scanned again and that scan closed their day. The phone now repeats what
 * the server said last — for today only, per person — and otherwise admits it does not know.
 */

const store = new Map<string, string>()
beforeEach(() => {
  store.clear()
  vi.stubGlobal('localStorage', {
    getItem: (k: string) => store.get(k) ?? null,
    setItem: (k: string, v: string) => void store.set(k, v),
    removeItem: (k: string) => void store.delete(k),
  })
  vi.useFakeTimers()
  vi.setSystemTime(new Date('2026-09-18T04:00:00Z'))   // 08:00 in Baku
})
afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

const rec = { recordId: 'r', attendanceDate: '2026-09-18', checkInAtUtc: '2026-09-18T03:38:00Z', checkOutAtUtc: null } as unknown as AttendanceRecord

describe('the last word from the server about today', () => {
  it('is what the phone repeats with no signal, with when it was said', () => {
    rememberToday('emp-1', rec)

    expect(knownToday('emp-1')).toEqual({ record: rec, atMs: Date.parse('2026-09-18T04:00:00Z') })
  })

  it('«no scan yet» is remembered as such — a real answer, not the absence of one', () => {
    rememberToday('emp-1', null)

    expect(knownToday('emp-1')).toEqual({ record: null, atMs: expect.any(Number) })
  })

  it('is never yesterday\'s', () => {
    rememberToday('emp-1', rec)
    vi.setSystemTime(new Date('2026-09-18T21:00:00Z'))   // 01:00 on the 19th in Baku

    expect(knownToday('emp-1')).toBeNull()
  })

  it('belongs to one person — a crew phone does not show A\'s day to B', () => {
    rememberToday('emp-1', rec)

    expect(knownToday('emp-2')).toBeNull()
  })

  it('nothing remembered is nothing known', () => {
    expect(knownToday('emp-1')).toBeNull()
    expect(knownToday(null)).toBeNull()
  })
})

describe('what the night card needs, kept for a phone with no signal (Faza 1.1, SF-2)', () => {
  // 08:00 on the 18th in Baku: yesterday is the 17th.
  const row = (date: string, checkIn: string, checkOut: string | null = null, recordId = `r-${date}`) =>
    ({ recordId, attendanceDate: date, checkInAtUtc: checkIn, checkOutAtUtc: checkOut }) as unknown as AttendanceRecord

  it('keeps the hours and the last two days of the history — not the years before them', () => {
    rememberShift('emp-1', { shiftStart: '20:00', shiftEnd: '06:00', isFlexible: false })
    rememberRecords('emp-1', [
      row('2026-09-18', '2026-09-18T03:00:00Z'),
      row('2026-09-17', '2026-09-17T16:00:00Z'),
      row('2026-09-16', '2026-09-16T16:00:00Z', '2026-09-17T02:00:00Z'),
    ], 'all')

    expect(knownDayFacts('emp-1')).toEqual({
      shiftStart: '20:00', shiftEnd: '06:00', isFlexible: false,
      records: [row('2026-09-18', '2026-09-18T03:00:00Z'), row('2026-09-17', '2026-09-17T16:00:00Z')],
    })
  })

  it("today's answer takes the place of the same stretch, and the history replaces everything", () => {
    rememberRecords('emp-1', [row('2026-09-17', '2026-09-17T16:00:00Z')], 'all')
    rememberRecords('emp-1', [row('2026-09-17', '2026-09-17T16:00:00Z', '2026-09-18T02:00:00Z')], 'merge')
    expect(knownDayFacts('emp-1')?.records).toEqual([row('2026-09-17', '2026-09-17T16:00:00Z', '2026-09-18T02:00:00Z')])

    rememberRecords('emp-1', [row('2026-09-18', '2026-09-18T05:00:00Z')], 'all')
    expect(knownDayFacts('emp-1')?.records).toEqual([row('2026-09-18', '2026-09-18T05:00:00Z')])
  })

  it('a check-out the server confirmed closes the kept night — by its id, or by its arrival', () => {
    rememberRecords('emp-1', [row('2026-09-17', '2026-09-17T16:00:00Z')], 'all')
    rememberCheckOut('emp-1', { recordId: 'r-2026-09-17', checkOutAtUtc: '2026-09-18T02:00:00Z' })
    expect(knownDayFacts('emp-1')?.records[0]?.checkOutAtUtc).toBe('2026-09-18T02:00:00Z')

    rememberRecords('emp-2', [row('2026-09-17', '2026-09-17T16:00:00Z', null, '')], 'all')
    rememberCheckOut('emp-2', { checkInAtUtc: '2026-09-17T16:00:00Z', checkOutAtUtc: '2026-09-18T02:00:00Z' })
    expect(knownDayFacts('emp-2')?.records[0]?.checkOutAtUtc).toBe('2026-09-18T02:00:00Z')
  })

  it('belongs to one person, and nothing kept is nothing known', () => {
    rememberShift('emp-1', { shiftStart: '20:00', shiftEnd: '06:00' })
    expect(knownDayFacts('emp-2')).toBeNull()
    expect(knownDayFacts(null)).toBeNull()
  })

  it("a check-out closing last night's carried answer leaves today's remembered word as «nothing yet» (re-review, SF-A)", () => {
    // 05:00: the server carried last night over and the phone kept that as today's answer. 06:30: the drain delivered
    // the 06:00 exit. Read at 09:00 with no signal, the kept answer still said «last night, open».
    vi.setSystemTime(new Date('2026-09-18T01:00:00Z')) // 05:00
    const carried = row('2026-09-17', '2026-09-17T18:00:00Z')
    rememberToday('emp-1', { ...carried, carriedOver: true } as AttendanceRecord)
    vi.setSystemTime(new Date('2026-09-18T02:30:00Z')) // 06:30
    rememberCheckOut('emp-1', { recordId: 'r-2026-09-17', checkInAtUtc: '2026-09-17T18:00:00Z', checkOutAtUtc: '2026-09-18T02:00:00Z' })

    expect(knownToday('emp-1')).toEqual({ record: null, atMs: Date.parse('2026-09-18T02:30:00Z') })
  })

  it("today's own session closed: closed in the remembered answer — and on «Elastik» open for the next session", () => {
    rememberShift('emp-1', { isFlexible: true })
    rememberToday('emp-1', row('2026-09-18', '2026-09-18T02:00:00Z'))
    rememberCheckOut('emp-1', { recordId: 'r-2026-09-18', checkOutAtUtc: '2026-09-18T03:30:00Z' })

    expect(knownToday('emp-1')?.record).toMatchObject({ checkOutAtUtc: '2026-09-18T03:30:00Z', mayScanAgain: true })
  })

  it('an «AlreadyRecorded» answer gives only a time: it closes the remembered open stretch begun before it', () => {
    rememberToday('emp-1', { ...row('2026-09-17', '2026-09-17T18:00:00Z'), carriedOver: true } as AttendanceRecord)
    rememberCheckOut('emp-1', { checkOutAtUtc: '2026-09-18T02:00:00Z' })

    expect(knownToday('emp-1')?.record).toBeNull()
  })

  it('a check-out of another stretch leaves the remembered answer as it was — the control', () => {
    const open = row('2026-09-18', '2026-09-18T02:00:00Z')
    rememberToday('emp-1', open)
    rememberCheckOut('emp-1', { recordId: 'r-other', checkInAtUtc: '2026-09-17T09:00:00Z', checkOutAtUtc: '2026-09-17T18:00:00Z' })

    expect(knownToday('emp-1')?.record).toEqual(open)
  })

  it('a corrupted value is nothing known, not a broken screen', () => {
    store.set('attendanceqr.dayFacts.emp-1', '{not json')
    expect(knownDayFacts('emp-1')).toBeNull()
    store.set('attendanceqr.dayFacts.emp-1', JSON.stringify({ shiftStart: '20:00', records: 'nope' }))
    expect(knownDayFacts('emp-1')).toEqual({ shiftStart: '20:00', records: [] })
  })
})
