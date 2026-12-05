import { describe, expect, it } from 'vitest'
import type { AttendanceRecord } from '../api/attendance'
import { dayRules, type DayFacts } from './att'

/**
 * Last night «now», against what the server has said about today (Faza 1.1 review, SHOULD-FIX A).
 *
 * With the new /me/today an empty answer (204) means: no row today, and no night to carry over. Rows the phone kept go
 * stale whenever a night is closed some other way than a live check-out on the scan screen. So once the server has
 * answered, kept rows say nothing about now — they still say what last night was at the moment of a queued tap.
 */
const IN = '2026-12-04T14:00:00.000Z' // «Elastik», in at 18:00 on the 4th
const AT_0900 = new Date('2026-12-05T05:00:00Z')
const keptOpen = [{ recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: IN, checkOutAtUtc: null } as AttendanceRecord]
const facts = (more: Partial<DayFacts>): DayFacts => ({ isFlexible: true, records: keptOpen, ...more })

describe('last night, now', () => {
  it('the server answered «nothing today», and the open row is only the phone\'s memory: no night now', () => {
    expect(dayRules(facts({ answered: true, kept: true })).nightNow(AT_0900)).toBeNull()
  })

  it('…but at the moment of a tap still on the phone, that row is still what last night was', () => {
    expect(dayRules(facts({ answered: true, kept: true })).nightAt(new Date('2026-12-04T22:00:00Z'))).toMatchObject({ checkIn: IN })
  })

  it('no answer to be had: the kept night is the best word there is', () => {
    expect(dayRules(facts({ answered: false, kept: true })).nightNow(AT_0900)).toMatchObject({ checkIn: IN, flexible: true })
  })

  it('rows the server has just sent are not memory: they count, answered or not', () => {
    expect(dayRules(facts({ answered: true, kept: false })).nightNow(AT_0900)).toMatchObject({ checkIn: IN })
  })

  it('the server\'s own word — a night carried over — stands over everything', () => {
    const carried = [{ ...keptOpen[0]!, carriedOver: true }]
    expect(dayRules(facts({ answered: true, kept: true, records: carried })).nightNow(AT_0900)).toMatchObject({ checkIn: IN })
  })
})
