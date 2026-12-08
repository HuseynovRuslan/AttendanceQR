import { describe, expect, it } from 'vitest'
import type { AttendanceRecord } from '../api/attendance'
import { nightMayOpenAfterExit, nightMayOpenNow, type DayFacts, type TodayState } from './att'

/**
 * The server's NightScanRules.MayOpenNightAfterMorningBlocks on the phone (08.12.2026, round 2 — the independent review's
 * re-check). /me/today's «may this day take another scan?» holds for the moment it was given; with no signal later the
 * phone read a remembered «finished» as the day's last word, and a night worker could not scan tonight's arrival at all.
 */
const DAY = '2026-12-05'
const row = (inIso: string, outIso: string | null, p: Partial<AttendanceRecord> = {}) =>
  ({ recordId: 'r', attendanceDate: DAY, checkInAtUtc: inIso, checkOutAtUtc: outIso, ...p }) as AttendanceRecord
const at = (iso: string) => new Date(iso)
const night = (records: AttendanceRecord[], more: Partial<DayFacts> = {}): DayFacts =>
  ({ shiftStart: '20:00', shiftEnd: '06:00', isFlexible: false, records, ...more })

const MORNING = row('2026-12-05T03:46:00.000Z', '2026-12-05T13:51:00.000Z') // 07:46 → 17:51 in Baku

describe('a night worker\'s evening after a finished morning (20:00–06:00)', () => {
  it('takes tonight\'s arrival from two hours before the shift', () => {
    expect(nightMayOpenNow(night([MORNING]), at('2026-12-05T14:00:00.000Z'))).toBe(true)   // 18:00
    expect(nightMayOpenNow(night([MORNING]), at('2026-12-05T13:59:00.000Z'))).toBe(false)  // 17:59
  })

  it('a morning closed at any hour counts — the stretch began before noon', () => {
    const closedAtOne = row('2026-12-05T05:00:00.000Z', '2026-12-05T09:00:00.000Z')      // 09:00 → 13:00
    expect(nightMayOpenNow(night([closedAtOne]), at('2026-12-05T15:00:00.000Z'))).toBe(true)
  })

  it('every stretch must have begun before noon and be closed', () => {
    const afternoon = row('2026-12-05T09:00:00.000Z', '2026-12-05T11:00:00.000Z')        // 13:00 → 15:00
    const open = row('2026-12-05T05:00:00.000Z', null)
    expect(nightMayOpenNow(night([MORNING, afternoon]), at('2026-12-05T15:00:00.000Z'))).toBe(false)
    expect(nightMayOpenNow(night([open]), at('2026-12-05T15:00:00.000Z'))).toBe(false)
    expect(nightMayOpenNow(night([]), at('2026-12-05T15:00:00.000Z'))).toBe(false)
  })

  it('only for a night starting at noon or later — never a day shift, never «Elastik», never without the hours', () => {
    const when = at('2026-12-05T15:00:00.000Z')
    expect(nightMayOpenNow(night([MORNING], { shiftStart: '08:00', shiftEnd: '17:00' }), when)).toBe(false)
    expect(nightMayOpenNow(night([MORNING], { shiftStart: '10:00', shiftEnd: '06:00' }), when)).toBe(false)
    expect(nightMayOpenNow(night([MORNING], { isFlexible: true }), when)).toBe(false)
    expect(nightMayOpenNow(night([MORNING], { shiftStart: null }), when)).toBe(false)
    expect(nightMayOpenNow(null, when)).toBe(false)
  })

  it('yesterday\'s rows are not today\'s', () => {
    const yesterdays = row('2026-12-04T03:46:00.000Z', '2026-12-04T13:51:00.000Z', { attendanceDate: '2026-12-04' })
    expect(nightMayOpenNow(night([yesterdays]), at('2026-12-05T15:00:00.000Z'))).toBe(false)
  })
})

describe('the morning finished on the phone — its exit still in the queue (the review\'s last look)', () => {
  const open = row('2026-12-05T03:46:00.000Z', null)                                         // 07:46, still open on the server
  const done = (more: Partial<Extract<TodayState, { kind: 'done' }>> = {}): TodayState =>
    ({ kind: 'done', checkIn: '2026-12-05T03:46:00.000Z', checkOut: '2026-12-05T13:51:00.000Z', pending: true, ...more })

  it('reads the stretch as closed at its queued exit: tonight opens from the early tolerance on', () => {
    expect(nightMayOpenAfterExit(night([open]), done(), at('2026-12-05T14:10:00.000Z'))).toBe(true)    // 18:10
    expect(nightMayOpenAfterExit(night([open]), done(), at('2026-12-05T13:55:00.000Z'))).toBe(false)   // 17:55
  })

  it('never for last night\'s stretch, nor without the hours', () => {
    expect(nightMayOpenAfterExit(night([open]), done({ night: true }), at('2026-12-05T14:10:00.000Z'))).toBe(false)
    expect(nightMayOpenAfterExit(null, done(), at('2026-12-05T14:10:00.000Z'))).toBe(false)
    expect(nightMayOpenAfterExit(night([open], { shiftStart: '08:00', shiftEnd: '17:00' }), done(), at('2026-12-05T14:10:00.000Z'))).toBe(false)
  })
})
