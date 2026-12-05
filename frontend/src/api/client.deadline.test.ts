import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiRequest } from './client'

/**
 * A request's deadline, on an engine that cannot keep one by itself (audit P2-g).
 *
 * `AbortSignal.timeout` came with Chrome 103 and `AbortSignal.any` with 116. On an older Android WebView the scan's
 * 20 s deadline simply did not exist: a request on a wedged connection never settled, the scan screen stood on
 * «Yoxlanılır…» for good, and the tap never reached the offline queue. A caller's own signal was dropped as well
 * whenever a deadline was set.
 */
const realTimeout = Object.getOwnPropertyDescriptor(AbortSignal, 'timeout')
const realAny = Object.getOwnPropertyDescriptor(AbortSignal, 'any')

/** An engine from before AbortSignal.timeout and AbortSignal.any: neither is there at all. */
function oldEngine() {
  delete (AbortSignal as { timeout?: unknown }).timeout
  delete (AbortSignal as { any?: unknown }).any
  expect('timeout' in AbortSignal || 'any' in AbortSignal).toBe(false)
}

type Init = RequestInit & { signal?: AbortSignal }

/** A connection that never answers — and, like a bridged fetch, does not even stop when told to. */
function wedged() {
  const calls: Init[] = []
  vi.stubGlobal('fetch', vi.fn((_url: string, init: Init) => {
    calls.push(init)
    return new Promise(() => {})
  }))
  return calls
}

/** A promise's outcome so far, without waiting for it. */
function watch(p: Promise<unknown>) {
  const seen: { settled: boolean; error?: unknown } = { settled: false }
  p.then(() => { seen.settled = true }, (error) => { seen.settled = true; seen.error = error })
  return seen
}

beforeEach(() => {
  vi.useFakeTimers()
})
afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
  if (realTimeout) Object.defineProperty(AbortSignal, 'timeout', realTimeout)
  if (realAny) Object.defineProperty(AbortSignal, 'any', realAny)
})

describe('a request with a deadline, where the engine has no AbortSignal.timeout', () => {
  it('is given up at its deadline — not before, and not never', async () => {
    oldEngine()
    const calls = wedged()
    const seen = watch(apiRequest('/api/attendance/scan', { method: 'POST', body: {}, auth: false, timeoutMs: 20_000 }))

    await vi.advanceTimersByTimeAsync(19_999)
    expect(seen.settled).toBe(false)

    await vi.advanceTimersByTimeAsync(1)
    expect(seen.settled).toBe(true)
    expect(seen.error).toMatchObject({ name: 'TimeoutError' })
    // And the request itself is told to stop, so a fetch that listens lets the connection go.
    expect(calls[0].signal?.aborted).toBe(true)
  })

  it('lets go of its timer once the answer is in', async () => {
    oldEngine()
    vi.stubGlobal('fetch', vi.fn(async () => ({ status: 200, text: async () => '{"ok":true}' })))

    const res = await apiRequest('/health', { auth: false, timeoutMs: 5_000 })

    expect(res).toMatchObject({ status: 200, data: { ok: true } })
    expect(vi.getTimerCount()).toBe(0)
  })

  it('keeps the deadline while the body is read — headers in, a body that never comes', async () => {
    oldEngine()
    vi.stubGlobal('fetch', vi.fn(async () => ({ status: 200, text: () => new Promise(() => {}) })))
    const seen = watch(apiRequest('/api/attendance/scan', { method: 'POST', body: {}, auth: false, timeoutMs: 20_000 }))

    await vi.advanceTimersByTimeAsync(20_000)

    expect(seen.error).toMatchObject({ name: 'TimeoutError' })
  })

  it("still stops at the caller's own signal", async () => {
    oldEngine()
    wedged()
    const stop = new AbortController()
    const seen = watch(apiRequest('/api/super/tenants', { auth: false, timeoutMs: 20_000, signal: stop.signal }))

    stop.abort()
    await vi.advanceTimersByTimeAsync(0)

    expect(seen.error).toMatchObject({ name: 'AbortError' })
  })

  it('stops at once for a caller whose signal had already been aborted', async () => {
    oldEngine()
    wedged()
    const stop = new AbortController()
    stop.abort()
    const seen = watch(apiRequest('/api/super/tenants', { auth: false, timeoutMs: 20_000, signal: stop.signal }))

    await vi.advanceTimersByTimeAsync(0)

    expect(seen.error).toMatchObject({ name: 'AbortError' })
  })
})

describe('where the engine has AbortSignal.timeout and AbortSignal.any', () => {
  it("no longer drops the caller's signal when a deadline is set", async () => {
    wedged()
    const stop = new AbortController()
    const seen = watch(apiRequest('/api/super/tenants', { auth: false, timeoutMs: 20_000, signal: stop.signal }))

    stop.abort()
    await vi.advanceTimersByTimeAsync(0)

    expect(seen.error).toMatchObject({ name: 'AbortError' })
  })
})

describe('a request with neither deadline nor signal', () => {
  it('goes out as it always did', async () => {
    const fetch = vi.fn(async (_url: string, _init: Init) => ({ status: 204, text: async () => '' }))
    vi.stubGlobal('fetch', fetch)

    const res = await apiRequest('/api/me', { auth: false })

    expect(res).toMatchObject({ status: 204, data: null })
    expect(fetch.mock.calls[0][1].signal).toBeUndefined()
  })
})
