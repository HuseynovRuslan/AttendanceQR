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
})

describe('what is still a step of its own', () => {
  it('an arrival half an hour after the stretch closed', () => {
    expect(withPendingScans(againDay, [tap('13:30:00', '13:30:01')], DAY, { recorded }))
      .toEqual({ kind: 'in', checkIn: at('13:30:00'), pending: true })
  })

  it('a tap queued at once, with a record half a minute after it: that record is another scan', () => {
    // Queued a second after it was taken — its send never got far — so the server cannot have stamped it 30 s later.
    expect(withPendingScans(againDay, [tap('13:00:00', '13:00:01')], DAY, { recorded: [at('05:00:00'), at('13:00:30')] }).kind)
      .toBe('in')
  })
})
