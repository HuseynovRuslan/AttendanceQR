import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  firstPosition, getPosition, insideFence, PERMISSION_ANSWER_MS, permissionState, POOR_ACCURACY_METERS,
  POSITION_BUDGET_MS, POSITION_MAX_AGE_MS, REFINE_MS, type GeoResult,
} from './geo'

/**
 * What the phone hands back, and when. Real phones answer the watch asynchronously and often more
 * than once — a cell-tower estimate first, satellites later — which is the whole story here.
 */
type Emit = { at: number; accuracy: number } | { at: number; deny: true }

function fakePhone(script: Emit[], network?: { at: number; accuracy: number }) {
  const clearWatch = vi.fn()
  // `_options` is declared so a test can read what the phone was asked for (maximumAge).
  const watchPosition = vi.fn((ok: PositionCallback, fail?: PositionErrorCallback | null, _options?: PositionOptions) => {
    for (const e of script) {
      setTimeout(() => {
        if ('deny' in e) fail?.({ code: 1, message: 'denied' } as GeolocationPositionError)
        else ok({ coords: { latitude: 40.34, longitude: 49.84, accuracy: e.accuracy }, timestamp: e.at } as GeolocationPosition)
      }, e.at)
    }
    return 7
  })
  // The coarse network attempt that runs only when the watch produced nothing at all.
  const getCurrentPosition = vi.fn((ok: PositionCallback, fail?: PositionErrorCallback | null) => {
    setTimeout(() => {
      if (network) ok({ coords: { latitude: 40.34, longitude: 49.84, accuracy: network.accuracy }, timestamp: 0 } as GeolocationPosition)
      else fail?.({ code: 3, message: 'timeout' } as GeolocationPositionError)
    }, network?.at ?? 100)
  })
  vi.stubGlobal('navigator', { geolocation: { watchPosition, clearWatch, getCurrentPosition } })
  return { clearWatch, getCurrentPosition, watchPosition }
}

/** Starts a lookup and exposes its result as soon as it settles, so a test can ask "not yet?". */
function start() {
  const box: { result?: GeoResult } = {}
  void getPosition().then((r) => { box.result = r })
  return box
}

const accuracyOf = (r?: GeoResult) => (r && r.ok ? r.coords.accuracy : undefined)

beforeEach(() => { vi.useFakeTimers() })
afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

describe('getPosition', () => {
  it('uses a good fix the moment it arrives', async () => {
    const phone = fakePhone([{ at: 400, accuracy: 12 }])
    const box = start()

    await vi.advanceTimersByTimeAsync(500)

    expect(accuracyOf(box.result)).toBe(12)
    expect(phone.clearWatch).toHaveBeenCalledWith(7)
  })

  it('does not settle for a cell-tower estimate while the satellites are still coming', async () => {
    // The Qafur Məmmədov Parkı morning, minus the ninety minutes: ±2000 m at once, a real fix a few
    // seconds later.
    fakePhone([{ at: 300, accuracy: 2000 }, { at: 6_000, accuracy: 8 }])
    const box = start()

    await vi.advanceTimersByTimeAsync(1_000)
    expect(box.result).toBeUndefined()

    await vi.advanceTimersByTimeAsync(5_100)
    expect(accuracyOf(box.result)).toBe(8)
  })

  it('still uses the coarse fix when nothing better comes — never worse than before', async () => {
    fakePhone([{ at: 300, accuracy: 2000 }])
    const box = start()

    await vi.advanceTimersByTimeAsync(300 + REFINE_MS - 100)
    expect(box.result).toBeUndefined()

    await vi.advanceTimersByTimeAsync(200)
    expect(accuracyOf(box.result)).toBe(2000)
  })

  it('keeps the best of several coarse fixes, not the latest', async () => {
    fakePhone([{ at: 300, accuracy: 2000 }, { at: 4_000, accuracy: 400 }, { at: 8_000, accuracy: 700 }])
    const box = start()

    await vi.advanceTimersByTimeAsync(300 + REFINE_MS + 100)

    expect(accuracyOf(box.result)).toBe(400)
  })

  it('stops waiting as soon as a refinement is good enough to judge a 150 m fence', async () => {
    fakePhone([{ at: 300, accuracy: 500 }, { at: 2_000, accuracy: POOR_ACCURACY_METERS }])
    const box = start()

    await vi.advanceTimersByTimeAsync(2_100)

    expect(accuracyOf(box.result)).toBe(POOR_ACCURACY_METERS)
  })

  it('never lets the refinement outlast the overall budget', async () => {
    // A coarse fix first seen at 40 s is answered at 45 s, not held until 55.
    fakePhone([{ at: 40_000, accuracy: 900 }])
    const box = start()

    await vi.advanceTimersByTimeAsync(45_100)

    expect(accuracyOf(box.result)).toBe(900)
  })

  it('ends at once on a refusal', async () => {
    fakePhone([{ at: 200, deny: true }])
    const box = start()

    await vi.advanceTimersByTimeAsync(300)

    expect(box.result).toEqual({ ok: false, kind: 'denied' })
  })

  it('leaves the cold start as it was: nothing from the sky → one network attempt', async () => {
    const phone = fakePhone([], { at: 1_000, accuracy: 800 })
    const box = start()

    await vi.advanceTimersByTimeAsync(45_000 + 1_100)

    expect(phone.getCurrentPosition).toHaveBeenCalledTimes(1)
    expect(accuracyOf(box.result)).toBe(800)
  })

  it('does not make the network attempt when the watch did produce a fix', async () => {
    const phone = fakePhone([{ at: 300, accuracy: 2000 }])
    const box = start()

    await vi.advanceTimersByTimeAsync(300 + REFINE_MS + 100)

    expect(accuracyOf(box.result)).toBe(2000)
    expect(phone.getCurrentPosition).not.toHaveBeenCalled()
  })

  it('always settles, even on a phone that never calls back at all', async () => {
    // A permission question nobody answers: no fix, no error, no timeout from the browser either.
    vi.stubGlobal('navigator', {
      geolocation: { watchPosition: vi.fn(() => 7), clearWatch: vi.fn(), getCurrentPosition: vi.fn() },
    })
    const box = start()

    await vi.advanceTimersByTimeAsync(POSITION_BUDGET_MS - 100)
    expect(box.result).toBeUndefined()

    await vi.advanceTimersByTimeAsync(200)
    expect(box.result).toEqual({ ok: false, kind: 'timeout' })
  })

  it('lets the phone answer an ordinary request from memory, and a fresh one never', async () => {
    const phone = fakePhone([{ at: 100, accuracy: 10 }])
    void getPosition()
    void getPosition(undefined, { fresh: true })
    await vi.advanceTimersByTimeAsync(200)

    expect(phone.watchPosition.mock.calls[0][2]).toMatchObject({ maximumAge: POSITION_MAX_AGE_MS })
    expect(phone.watchPosition.mock.calls[1][2]).toMatchObject({ maximumAge: 0 })
  })

  it('says when the fix it returns was handed over — the best one, not the last one', async () => {
    vi.setSystemTime(new Date('2026-12-03T08:00:00Z'))
    const began = Date.now()
    // The better fix comes first; a worse one after it must not make the answer look newer.
    fakePhone([{ at: 2_000, accuracy: 300 }, { at: 9_000, accuracy: 900 }])
    const box = start()

    await vi.advanceTimersByTimeAsync(2_000 + REFINE_MS + 100)

    expect(accuracyOf(box.result)).toBe(300)
    expect(box.result && box.result.ok && box.result.receivedAt).toBe(began + 2_000)
  })
})

describe('permissionState', () => {
  it('says «unknown» of a browser that never answers, instead of waiting on it', async () => {
    vi.stubGlobal('navigator', { permissions: { query: () => new Promise(() => {}) } })
    const box: { state?: string } = {}
    void permissionState().then((s) => { box.state = s })

    await vi.advanceTimersByTimeAsync(PERMISSION_ANSWER_MS + 50)

    expect(box.state).toBe('unknown')
  })

  it('passes on what the browser says', async () => {
    vi.stubGlobal('navigator', { permissions: { query: async () => ({ state: 'granted' }) } })
    await expect(permissionState()).resolves.toBe('granted')
  })
})

describe('a coarse fix already inside the fence', () => {
  // The fake phone always stands at 40.34, 49.84.
  const here = { latitude: 40.34, longitude: 49.84, radiusMeters: 150 }
  const elsewhere = { latitude: 40.35, longitude: 49.84, radiusMeters: 150 } // ~1.1 km north
  const accept = (fence: typeof here) => (c: GeolocationCoordinates) => insideFence(c, fence)
  const ask = (accepting: Promise<((c: GeolocationCoordinates) => boolean) | null>) => {
    const box: { result?: GeoResult } = {}
    void getPosition(undefined, { accept: accepting }).then((r) => { box.result = r })
    return box
  }
  const later = <T,>(ms: number, value: T) => new Promise<T>((resolve) => setTimeout(() => resolve(value), ms))

  it('is taken at once, and says it was not refined', async () => {
    const phone = fakePhone([{ at: 300, accuracy: 600 }])
    const box = ask(Promise.resolve(accept(here)))

    await vi.advanceTimersByTimeAsync(400)

    expect(box.result).toMatchObject({ ok: true, unrefined: true })
    expect(accuracyOf(box.result)).toBe(600)
    expect(phone.clearWatch).toHaveBeenCalledWith(7)
  })

  it('waits for the fence when the fix comes first, and no longer', async () => {
    fakePhone([{ at: 100, accuracy: 600 }])
    const box = ask(later(2_000, accept(here)))

    await vi.advanceTimersByTimeAsync(1_900)
    expect(box.result).toBeUndefined()

    await vi.advanceTimersByTimeAsync(200)
    expect(accuracyOf(box.result)).toBe(600)
  })

  it('outside the fence still gets the full time to refine', async () => {
    fakePhone([{ at: 300, accuracy: 600 }])
    const box = ask(Promise.resolve(accept(elsewhere)))

    await vi.advanceTimersByTimeAsync(300 + REFINE_MS - 100)
    expect(box.result).toBeUndefined()

    await vi.advanceTimersByTimeAsync(200)
    expect(accuracyOf(box.result)).toBe(600)
    expect(box.result).not.toHaveProperty('unrefined')
  })

  it('is not believed when the phone blurs its place on purpose', async () => {
    fakePhone([{ at: 300, accuracy: 2000 }])
    const box = ask(Promise.resolve(accept(here)))

    await vi.advanceTimersByTimeAsync(5_000)

    expect(box.result).toBeUndefined()
  })

  it('waits as before when the fence is not known', async () => {
    fakePhone([{ at: 300, accuracy: 600 }])
    const box = ask(Promise.resolve(null))

    await vi.advanceTimersByTimeAsync(5_000)

    expect(box.result).toBeUndefined()
  })
})

describe('firstPosition', () => {
  const fix = (accuracy: number): GeoResult =>
    ({ ok: true, coords: { latitude: 40.34, longitude: 49.84, accuracy } as GeolocationCoordinates, receivedAt: 1 })
  const after = (ms: number, result: GeoResult) => new Promise<GeoResult>((resolve) => setTimeout(() => resolve(result), ms))
  const settled = (p: Promise<GeoResult>) => {
    const box: { result?: GeoResult } = {}
    void p.then((r) => { box.result = r })
    return box
  }

  it('takes whichever request has a position first', async () => {
    // The one made ahead of time is still refining; the ordinary one answers from memory at once.
    const box = settled(firstPosition([after(8_000, fix(400)), after(50, fix(12))]))

    await vi.advanceTimersByTimeAsync(100)

    expect(accuracyOf(box.result)).toBe(12)
  })

  it('is not ended by the early request failing while the ordinary one is still looking', async () => {
    const box = settled(firstPosition([after(100, { ok: false, kind: 'timeout' }), after(3_000, fix(20))]))

    await vi.advanceTimersByTimeAsync(200)
    expect(box.result).toBeUndefined()

    await vi.advanceTimersByTimeAsync(3_000)
    expect(accuracyOf(box.result)).toBe(20)
  })

  it('reports the ordinary request’s refusal when nothing has a position', async () => {
    const box = settled(firstPosition([
      after(100, { ok: false, kind: 'unavailable' }),
      after(50, { ok: false, kind: 'denied' }),
    ]))

    await vi.advanceTimersByTimeAsync(200)

    expect(box.result).toEqual({ ok: false, kind: 'denied' })
  })
})
