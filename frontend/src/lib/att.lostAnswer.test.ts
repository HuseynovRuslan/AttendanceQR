import { describe, expect, it } from 'vitest'
import { withPendingScans, type PendingScan, type TodayState } from './att'

/**
 * A queued tap the server already holds (Faza 1.1, SF-4).
 *
 * The live send reached the server and was recorded; the answer was lost on the way back, and the phone kept the tap
 * under the same id. On a day that takes another stretch — «Elastik qrafik», a split shift, /me/today's mayScanAgain —
 * that queued check-out was read as a NEW arrival: «İşdəsiniz · Giriş 17:00 · 📴 · Çıxış et». The server stamps a live
 * scan with its own clock when the request arrives: after the tap, within the send's 20 s deadline — or after the
 * question it asked was answered — and never after the tap was put in the queue.
 */
const DAY = '2026-12-05'
const at = (hms: string) => `${DAY}T${hms}.000Z`
// 09:00–17:00 in Baku is 05:00–13:00 UTC.
const againDay: TodayState = { kind: 'none', again: 'second' }
const recorded = [at('05:00:00'), at('13:00:04')]
const tap = (hms: string, queuedHms?: string): PendingScan => ({
  clientTimestampUtc: at(hms),
  ...(queuedHms ? { queuedAtMs: Date.parse(at(queuedHms)) } : {}),
})

describe('a check-out the server recorded, its answer lost', () => {
  it('is not read as a new arrival — the day still takes its next stretch', () => {
    expect(withPendingScans(againDay, [tap('13:00:00', '13:00:21')], DAY, { recorded, flexible: true })).toEqual(againDay)
  })

  it('without the server\'s times it would be — the reading this replaces', () => {
    expect(withPendingScans(againDay, [tap('13:00:00', '13:00:21')], DAY, { flexible: true }).kind).toBe('in')
  })

  it('recorded after the question it asked was answered: still the same tap, up to when it was queued', () => {
    // «Siz artıq işdəsiniz — çıxırsınız?» read for a minute; the answer sent, recorded at 17:01:10, lost; queued at 17:01:30.
    const late = [at('05:00:00'), at('13:01:10')]
    expect(withPendingScans(againDay, [tap('13:00:00', '13:01:30')], DAY, { recorded: late })).toEqual(againDay)
  })

  it('a phone clock a few seconds ahead of the server\'s is the same tap', () => {
    const behind = [at('05:00:00'), at('12:59:57')]
    expect(withPendingScans(againDay, [tap('13:00:00', '13:00:02')], DAY, { recorded: behind })).toEqual(againDay)
  })

  it.each([
    ['two minutes fast', '13:02:00', '13:02:21'],
    ['two minutes slow', '12:58:00', '12:58:21'],
  ])('a phone clock %s is still the same tap — no new arrival (review NIT 2)', (_skew, tapAt, queuedAt) => {
    // The server stamped the live exit at 17:00:04 by ITS clock; the phone stamped the tap by its own.
    expect(withPendingScans(againDay, [tap(tapAt, queuedAt)], DAY, { recorded, flexible: true })).toEqual(againDay)
  })
})

describe('what is still a step of its own', () => {
  it('an arrival half an hour after the stretch closed', () => {
    expect(withPendingScans(againDay, [tap('13:30:00', '13:30:01')], DAY, { recorded }))
      .toEqual({ kind: 'in', checkIn: at('13:30:00'), pending: true })
  })

  it('a tap six minutes clear of anything the server holds — outside its five-minute double-tap rules', () => {
    // Within five minutes either side of a recorded scan the server takes a replay as no new step (NIT 2); beyond them,
    // it is one. (A record half a minute after a tap, which this case used to show as a new arrival, is within them:
    // the replay is refused as too soon, or out of order.)
    expect(withPendingScans(againDay, [tap('13:06:00', '13:06:01')], DAY, { recorded: [at('05:00:00'), at('13:00:04')] }).kind)
      .toBe('in')
  })
})
