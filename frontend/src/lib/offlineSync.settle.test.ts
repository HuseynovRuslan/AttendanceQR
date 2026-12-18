import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * A scan the server has answered for, which a full phone could not then archive (Faza 1.1).
 *
 * settleScan writes the archive and takes the scan out of the queue in one transaction; a full phone aborts it. The
 * scan stayed queued, and every drain — the heartbeat, once a minute — sent it again, selfie and all, to be told the
 * same thing. It is now left alone for a while after each such failure, longer each time; the scans after it go on.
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

const queue: { clientScanId: string }[] = []
/** The ids whose archive write the phone aborts. */
const full = new Set<string>()
vi.mock('./offlineQueue', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./offlineQueue')>()),
  allScans: async () => [...queue],
  scansFor: async () => [...queue],
  settleScan: async (i: { clientScanId: string }) => {
    if (full.has(i.clientScanId)) throw new DOMException('The quota has been exceeded.', 'QuotaExceededError')
    queue.splice(queue.findIndex((s) => s.clientScanId === i.clientScanId), 1)
  },
}))
vi.mock('./scanFailures', () => ({ reportFailure: () => {}, flushFailures: async () => {} }))
vi.mock('./offlineRejects', () => ({ addReject: () => {} }))

import { resetSettleBackoff, SETTLE_BACKOFF_MS, syncOfflineScans } from './offlineSync'

const item = (id: string) => ({
  clientScanId: id, qrToken: 't', deviceFingerprint: 'fp', latitude: 40, longitude: 49, photoBase64: 'data:image/jpeg;base64,x',
  clientTimestampUtc: new Date().toISOString(), queuedAtMs: Date.now(), employeeId: 'emp-1',
})
const sentIds = () => apiRequest.mock.calls.map((c) => (c[1] as { body: { clientScanId: string } }).body.clientScanId)

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(new Date('2026-12-05T05:00:00Z'))
  apiRequest.mockReset()
  apiRequest.mockResolvedValue({ status: 200, data: { action: 'CheckIn' } })
  queue.length = 0
  full.clear()
  resetSettleBackoff()
})
afterEach(() => vi.useRealTimers())

describe('a scan answered for, that the phone could not archive', () => {
  it('is not sent again by the next drain — and the scans after it are', async () => {
    queue.push(item('full'), item('next'))
    full.add('full')
    await syncOfflineScans()
    expect(sentIds()).toEqual(['full', 'next'])

    queue.push(item('later'))
    vi.setSystemTime(new Date(Date.now() + 60_000)) // the heartbeat, a minute on
    await syncOfflineScans()

    expect(sentIds()).toEqual(['full', 'next', 'later'])
    expect(queue.map((s) => s.clientScanId)).toEqual(['full'])
  })

  it('is tried again after the pause, and the pause grows after another failure', async () => {
    queue.push(item('full'))
    full.add('full')
    await syncOfflineScans()

    vi.setSystemTime(new Date(Date.now() + SETTLE_BACKOFF_MS + 1))
    await syncOfflineScans()
    expect(sentIds()).toEqual(['full', 'full'])

    // The second pause is longer than the first.
    vi.setSystemTime(new Date(Date.now() + SETTLE_BACKOFF_MS + 1))
    await syncOfflineScans()
    expect(sentIds()).toEqual(['full', 'full'])

    // Room again: sent, archived, gone.
    full.clear()
    vi.setSystemTime(new Date(Date.now() + SETTLE_BACKOFF_MS))
    await syncOfflineScans()
    expect(sentIds()).toEqual(['full', 'full', 'full'])
    expect(queue).toEqual([])
  })
})
