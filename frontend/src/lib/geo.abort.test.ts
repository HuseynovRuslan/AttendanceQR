import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { getPosition } from './geo'

/**
 * A position request the screen no longer wants (audit 03.12.2026, P2-16).
 *
 * The scan screen's GPS watches ran on for up to 55 seconds after it closed — satellites on, battery spent, and
 * overlapping the next screen's own request. A request can now be stopped; it lets its watch go at once.
 */
let cleared: number[] = []
let watchers = 0
let fix: ((p: GeolocationPosition) => void) | null = null

beforeEach(() => {
  vi.useFakeTimers()
  cleared = []
  watchers = 0
  fix = null
  vi.stubGlobal('navigator', {
    geolocation: {
      watchPosition: (ok: (p: GeolocationPosition) => void) => { watchers++; fix = ok; return 7 },
      clearWatch: (id: number) => { cleared.push(id) },
      getCurrentPosition: () => { throw new Error('the network fallback must not run for a stopped request') },
    },
  })
})
afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

const coarse = { coords: { latitude: 40.4, longitude: 49.8, accuracy: 700 }, timestamp: 0 } as GeolocationPosition

describe('a stopped position request', () => {
  it('lets its watch go at once and answers with nothing when nothing was found', async () => {
    const stop = new AbortController()
    const answer = getPosition(undefined, { signal: stop.signal })
    await vi.advanceTimersByTimeAsync(1_000)

    stop.abort()
    await vi.advanceTimersByTimeAsync(0)

    expect(cleared).toEqual([7])
    await expect(answer).resolves.toEqual({ ok: false, kind: 'unavailable' })
  })

  it('answers with the best fix it had, if it had one', async () => {
    const stop = new AbortController()
    const answer = getPosition(undefined, { signal: stop.signal })
    fix?.(coarse)
    await vi.advanceTimersByTimeAsync(1_000)

    stop.abort()

    expect(await answer).toMatchObject({ ok: true, coords: { accuracy: 700 } })
    expect(cleared).toEqual([7])
  })

  it('starts no watch at all when it is already stopped', async () => {
    const stop = new AbortController()
    stop.abort()

    expect(await getPosition(undefined, { signal: stop.signal })).toEqual({ ok: false, kind: 'unavailable' })
    expect(watchers).toBe(0)
  })
})
