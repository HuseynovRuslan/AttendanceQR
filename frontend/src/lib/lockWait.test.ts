import { describe, expect, it } from 'vitest'
import { lockWait } from './lockWait'

describe('lockWait', () => {
  it('says minutes for the locks a typo meets', () => {
    expect(lockWait(5)).toBe('5 dəqiqə')
    expect(lockWait(119)).toBe('119 dəqiqə')
  })

  it("says hours for the day's lock (SEC-006), rounded up", () => {
    expect(lockWait(120)).toBe('2 saat')
    expect(lockWait(1380)).toBe('23 saat')
    expect(lockWait(1381)).toBe('24 saat')
  })
})
