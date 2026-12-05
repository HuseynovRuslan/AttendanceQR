import { afterEach, describe, expect, it, vi } from 'vitest'
import { companyDate, companyMonthStart, dayBefore } from './att'

/**
 * The company's calendar, never the phone's (Faza 1.1, review NITs).
 */
afterEach(() => vi.restoreAllMocks())

describe("the company's month", () => {
  it('begins on the 1st as Baku counts it — at 01:00 on 1 December it is December, whatever the phone says', () => {
    const oneAm = new Date('2026-11-30T21:00:00Z') // 01:00 on the 1st in Baku; still 30 November in UTC
    expect(companyMonthStart(oneAm)).toBe('2026-12-01')
    expect(companyMonthStart(oneAm, -1)).toBe('2026-11-01')
    expect(dayBefore(companyMonthStart(oneAm))).toBe('2026-11-30')
  })

  it('crosses the year', () => {
    expect(companyMonthStart(new Date('2027-01-15T08:00:00Z'), -1)).toBe('2026-12-01')
    expect(companyMonthStart(new Date('2026-12-15T08:00:00Z'), 1)).toBe('2027-01-01')
  })
})

describe('the date formatter', () => {
  it('is built once, not for every row and every tap it reads', () => {
    const built = vi.spyOn(Intl, 'DateTimeFormat')
    for (let i = 0; i < 50; i++) companyDate(new Date(Date.UTC(2026, 11, 5, i % 24)))

    expect(built.mock.calls.length).toBeLessThanOrEqual(1)
    expect(companyDate(new Date('2026-12-04T20:30:00Z'))).toBe('2026-12-05')
  })
})
