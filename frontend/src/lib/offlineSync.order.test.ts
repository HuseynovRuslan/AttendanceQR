// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * A live scan and the queue behind it (audit 03.12.2026, P0-2).
 *
 * A tap at 07:55 with no signal waits in the queue; at 08:10 the person taps again with a signal. If the live tap
 * overtakes the queued one, the server records 08:10 as the arrival and the 07:55 scan reaches a day that began
 * after it. So the person's own queued scans go first — but only ever as a courtesy: the live scan is never held
 * by a queue that cannot move, nor for longer than its budget.
 */
const apiRequest = vi.fn()
vi.mock('../api/client', () => ({
  apiRequest: (...a: unknown[]) => apiRequest(...a),
  getToken: () => 'jwt',
  // The drain tells «no token on this phone for the owner» (api/client) from a dropped line.
  isOwnerUnavailable: (e: unknown) => (e as { ownerUnavailable?: unknown } | null)?.ownerUnavailable === true,
}))
vi.mock('./jwt', () => ({ decodeJwt: () => ({ sub: 'emp-1' }) }))
vi.mock('./profiles', () => ({ listProfiles: () => [] }))

// The queue, as the real one behaves for this: settling takes an item out and says the queue changed.
const queue: { clientScanId: string; employeeId: string }[] = []
const settled: string[] = []
/** An IndexedDB that takes its time to open: every read of the queue waits this long. */
let readTakesMs = 0
vi.mock('./offlineQueue', async (importOriginal) => {
  const real = await importOriginal<typeof import('./offlineQueue')>()
  return {
    ...real,
    allScans: async () => [...queue],
    scansFor: async (who: string | null) => {
      if (readTakesMs) await new Promise((r) => setTimeout(r, readTakesMs))
      return queue.filter((s) => s.employeeId === who)
    },
    settleScan: async (i: { clientScanId: string }) => {
      const at = queue.findIndex((s) => s.clientScanId === i.clientScanId)
      if (at >= 0) queue.splice(at, 1)
      settled.push(i.clientScanId)
      window.dispatchEvent(new Event(real.QUEUE_CHANGED))
    },
  }
})
vi.mock('./scanFailures', () => ({ reportFailure: () => {}, flushFailures: async () => {} }))
vi.mock('./offlineRejects', () => ({ addReject: () => {} }))

import { sendOwnQueueFirst, syncOfflineScans } from './offlineSync'

function item(id: string, employeeId = 'emp-1') {
  return {
    clientScanId: id, qrToken: 't', deviceFingerprint: 'fp', latitude: 40, longitude: 49,
    clientTimestampUtc: new Date().toISOString(), queuedAtMs: Date.now(), employeeId,
  }
}

/** Resolves after `ms` of fake time, letting promises run in between. */
const after = (ms: number) => vi.advanceTimersByTimeAsync(ms)

/** A line that never answers: the request fails only when its own deadline does, as a real fetch would. */
const hangs = (_path: string, options: { timeoutMs?: number }) =>
  new Promise((_, fail) => setTimeout(() => fail(new DOMException('timed out', 'TimeoutError')), options.timeoutMs ?? 1e9))

beforeEach(() => {
  vi.useFakeTimers()
  apiRequest.mockReset()
  queue.length = 0
  settled.length = 0
  readTakesMs = 0
})
afterEach(async () => {
  // A drain a test left running is module state: let it end, or the next test would join it.
  await after(120_000)
  vi.useRealTimers()
})

describe('a live scan with the same person’s scans still queued', () => {
  it('waits for them to be sent first, and no longer', async () => {
    queue.push(item('07:55'))
    apiRequest.mockImplementation(async () => {
      await new Promise((r) => setTimeout(r, 300))
      return { status: 200, data: { action: 'CheckIn' } }
    })

    let done = false
    void sendOwnQueueFirst('emp-1', 8_000).then(() => { done = true })
    await after(250)
    expect(done).toBe(false)
    await after(100)

    expect(done).toBe(true)
    expect(settled).toEqual(['07:55'])
  })

  it('costs nothing when nothing is queued', async () => {
    let done = false
    void sendOwnQueueFirst('emp-1', 8_000).then(() => { done = true })
    await after(0)

    expect(done).toBe(true)
    expect(apiRequest).not.toHaveBeenCalled()
  })

  it('joins a drain already under way instead of sending the same scan twice', async () => {
    queue.push(item('07:55'))
    apiRequest.mockImplementation(async () => {
      await new Promise((r) => setTimeout(r, 300))
      return { status: 200, data: { action: 'CheckIn' } }
    })
    void syncOfflineScans()

    let done = false
    void sendOwnQueueFirst('emp-1', 8_000).then(() => { done = true })
    await after(400)

    expect(done).toBe(true)
    expect(apiRequest).toHaveBeenCalledTimes(1)
  })

  it('does not wait for other people’s queued scans on a shared phone', async () => {
    queue.push(item('mine'), item('theirs', 'emp-2'))
    apiRequest.mockResolvedValue({ status: 200, data: { action: 'CheckIn' } })

    let done = false
    void sendOwnQueueFirst('emp-1', 8_000).then(() => { done = true })
    await after(10)

    expect(done).toBe(true)
    expect(settled).toEqual(['mine'])
  })

  it('stops waiting at once when the queue cannot move — no line', async () => {
    queue.push(item('07:55'))
    apiRequest.mockRejectedValue(new TypeError('fetch failed'))

    let done = false
    void sendOwnQueueFirst('emp-1', 8_000).then(() => { done = true })
    await after(10)

    expect(done).toBe(true)
    // One drain of its own, and not a second round of a queue that has just said it cannot go.
    expect(apiRequest).toHaveBeenCalledTimes(1)
    expect(queue).toHaveLength(1)
  })

  it('stops waiting at once when the server is unwell — one stuck scan must not hold up every scan after it', async () => {
    queue.push(item('poison'))
    apiRequest.mockResolvedValue({ status: 500, data: null })

    let done = false
    void sendOwnQueueFirst('emp-1', 8_000).then(() => { done = true })
    await after(10)

    expect(done).toBe(true)
    expect(queue).toHaveLength(1)
  })

  it('never waits past its budget, however long the line hangs', async () => {
    queue.push(item('07:55'))
    apiRequest.mockImplementation(hangs)

    let done = false
    void sendOwnQueueFirst('emp-1', 8_000).then(() => { done = true })
    await after(7_900)
    expect(done).toBe(false)
    await after(200)

    expect(done).toBe(true)
  })

  it('nor past it for the queue\'s own first read — an IndexedDB that takes ten seconds to open (Faza 1.1)', async () => {
    queue.push(item('07:55'))
    readTakesMs = 10_000

    let done = false
    void sendOwnQueueFirst('emp-1', 8_000).then(() => { done = true })
    await after(7_900)
    expect(done).toBe(false)
    await after(200)

    expect(done).toBe(true)
    expect(apiRequest).not.toHaveBeenCalled()
  })
})

describe('the drain itself', () => {
  it('gives up on a request that hangs, instead of holding every later drain behind it', async () => {
    queue.push(item('07:55'))
    apiRequest.mockImplementation(hangs)

    let done = false
    void syncOfflineScans().then(() => { done = true })
    await after(59_000)
    expect(done).toBe(false)
    await after(2_000)

    expect(done).toBe(true)
    expect(queue).toHaveLength(1)
  })

  it('gives a selfie on a slow line a minute, not the live scan\'s 20 s — nobody is waiting on it (Faza 1.1)', async () => {
    queue.push(item('07:55'))
    apiRequest.mockResolvedValue({ status: 200, data: { action: 'CheckIn' } })
    await syncOfflineScans()

    expect(apiRequest).toHaveBeenCalledWith('/api/attendance/scan', expect.objectContaining({ timeoutMs: 60_000 }))
  })
})
