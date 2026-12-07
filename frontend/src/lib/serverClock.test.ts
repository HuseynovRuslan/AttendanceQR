// @vitest-environment jsdom
import { beforeEach, describe, expect, it } from 'vitest'
import { lastServerTime, noteServerDate } from './serverClock'

/**
 * SEC-003: the newest server time the phone has seen. An offline scan carries it, and the server marks a scan timed
 * earlier than it (a clock moved back). It must only ever move forward and must never throw on what it is handed.
 */
describe('serverClock', () => {
  beforeEach(() => localStorage.clear())

  it('is undefined until a server answer has been seen', () => {
    expect(lastServerTime()).toBeUndefined()
  })

  it('keeps the Date header of an answer, as ISO', () => {
    noteServerDate('Mon, 07 Dec 2026 10:00:00 GMT')
    expect(lastServerTime()).toBe('2026-12-07T10:00:00.000Z')
  })

  it('only moves forward — an older answer (a cached one) does not wind it back', () => {
    noteServerDate('Mon, 07 Dec 2026 10:00:00 GMT')
    noteServerDate('Sun, 06 Dec 2026 09:00:00 GMT')
    expect(lastServerTime()).toBe('2026-12-07T10:00:00.000Z')
    noteServerDate('Mon, 07 Dec 2026 10:05:00 GMT')
    expect(lastServerTime()).toBe('2026-12-07T10:05:00.000Z')
  })

  it('ignores a missing or unreadable header, and survives garbage in storage', () => {
    noteServerDate(null)
    noteServerDate(undefined)
    noteServerDate('')
    noteServerDate('not a date')
    expect(lastServerTime()).toBeUndefined()
    localStorage.setItem('attendanceqr.lastServerTime', '{garbage')
    expect(lastServerTime()).toBeUndefined()
    noteServerDate('Mon, 07 Dec 2026 10:00:00 GMT')
    expect(lastServerTime()).toBe('2026-12-07T10:00:00.000Z')
  })

  it('does not depend on the phone clock at all — a phone set two days back keeps the real server time', () => {
    // The whole point: the value comes from the server's header, never from Date.now().
    noteServerDate('Mon, 07 Dec 2026 10:00:00 GMT')
    expect(Date.parse(lastServerTime()!)).toBe(Date.UTC(2026, 11, 7, 10, 0, 0))
  })
})
