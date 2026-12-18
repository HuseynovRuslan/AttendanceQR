import { beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * A queued scan the server keeps failing on (audit 03.12.2026, P1-1).
 *
 * The server answers an exception of its own with 500 (ServerErrors). Before, the phone could not even see that answer
 * — it looked like no network — and when it could, the drain stopped the whole pass on it like an outage. One scan the
 * server could never take then held the queue of every account on a crew phone, until it expired thirty days later.
 */
const apiRequest = vi.fn()
vi.mock('../api/client', () => ({
  apiRequest: (...a: unknown[]) => apiRequest(...a),
  getToken: () => 'jwt-active',
  // The drain tells «no token on this phone for the owner» (api/client) from a dropped line.
  isOwnerUnavailable: (e: unknown) => (e as { ownerUnavailable?: unknown } | null)?.ownerUnavailable === true,
}))
vi.mock('./jwt', () => ({ decodeJwt: () => ({ sub: 'emp-a' }) }))
vi.mock('./profiles', () => ({
  listProfiles: () => [
    { employeeId: 'emp-a', name: 'A', token: 'jwt-active', addedAtMs: 1 },
    { employeeId: 'emp-b', name: 'B', token: 'jwt-b', addedAtMs: 2 },
  ],
}))

type Item = {
  clientScanId: string; employeeId: string; qrToken: string; deviceFingerprint: string; latitude: number
  longitude: number; clientTimestampUtc: string; queuedAtMs: number; serverErrors?: number; firstServerErrorAtMs?: number
}
let queue: Item[] = []
const settled: { id: string; outcome: string; code?: string }[] = []
vi.mock('./offlineQueue', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./offlineQueue')>()),
  allScans: async () => queue,
  scansFor: async (who: string | null) => queue.filter((q) => q.employeeId === who),
  settleScan: async (i: Item, r: { outcome: string; code?: string }) => {
    queue = queue.filter((q) => q.clientScanId !== i.clientScanId)
    settled.push({ id: i.clientScanId, ...r })
  },
  // The real one writes the count back into IndexedDB; this keeps it in the array the same way.
  noteServerError: async (i: Item, nowMs: number) => {
    const at = queue.findIndex((q) => q.clientScanId === i.clientScanId)
    if (at < 0) return null
    queue[at] = { ...queue[at], serverErrors: (queue[at].serverErrors ?? 0) + 1, firstServerErrorAtMs: queue[at].firstServerErrorAtMs ?? nowMs }
    return queue[at]
  },
}))
const reportFailure = vi.fn()
vi.mock('./scanFailures', () => ({ reportFailure: (...a: unknown[]) => reportFailure(...a), flushFailures: async () => {} }))
const addReject = vi.fn()
vi.mock('./offlineRejects', () => ({ addReject: (...a: unknown[]) => addReject(...a) }))

import { syncOfflineScans } from './offlineSync'

const HOUR = 60 * 60 * 1000

function item(id: string, employeeId: string, extra: Partial<Item> = {}): Item {
  return {
    clientScanId: id, employeeId, qrToken: 't', deviceFingerprint: 'fp', latitude: 40, longitude: 49,
    clientTimestampUtc: new Date().toISOString(), queuedAtMs: Date.now(), ...extra,
  }
}

/** The server: fails on the scan named `poison`, records every other; /health as `healthy` says. */
function server({ healthy = true } = {}) {
  apiRequest.mockImplementation(async (path: string, opts: { body?: { clientScanId?: string } }) => {
    if (path === '/health') return { status: healthy ? 200 : 503, data: { status: healthy ? 'ok' : 'degraded' } }
    if (opts.body?.clientScanId === 'poison') return { status: 500, data: { error: 'ServerError' } }
    return { status: 200, data: { action: 'CheckIn' } }
  })
}
const sent = () => apiRequest.mock.calls.filter((c) => c[0] === '/api/attendance/scan').map((c) => c[1].body.clientScanId)

beforeEach(() => {
  apiRequest.mockReset()
  reportFailure.mockReset()
  addReject.mockReset()
  queue = []
  settled.length = 0
})

describe('a queued scan the server fails on', () => {
  it('holds only its own person’s queue — the other accounts on the phone still go', async () => {
    queue = [item('poison', 'emp-a'), item('a-later', 'emp-a'), item('b1', 'emp-b')]
    server()

    await syncOfflineScans()

    // A's later tap waits behind it, so A's taps still reach the server in the order they were made.
    expect(sent()).toEqual(['poison', 'b1'])
    expect(queue.map((q) => q.clientScanId)).toEqual(['poison', 'a-later'])
    expect(queue[0].serverErrors).toBe(1)
    // Not yet: one failure is not a verdict. Nobody is told anything was lost.
    expect(reportFailure).not.toHaveBeenCalled()
    expect(addReject).not.toHaveBeenCalled()
  })

  it('is set aside after failing three times over an hour — reported, kept, and the person’s next tap goes', async () => {
    queue = [
      item('poison', 'emp-a', { serverErrors: 2, firstServerErrorAtMs: Date.now() - HOUR - 1 }),
      item('a-later', 'emp-a'),
    ]
    server()

    await syncOfflineScans()

    expect(settled).toEqual([
      { id: 'poison', outcome: 'rejected', code: 'ServerError' },
      { id: 'a-later', outcome: 'sent', action: 'CheckIn' },
    ])
    // Filed under the scan's owner by name — the signed-in one's own too, so it cannot land on whoever is signed in
    // by the time the report goes out.
    expect(reportFailure).toHaveBeenCalledWith('OfflineServerError', undefined, expect.any(String), 'emp-a')
    expect(addReject).toHaveBeenCalledWith(expect.objectContaining({ kind: 'OfflineRejected', code: 'ServerError', employeeId: 'emp-a' }))
  })

  it('is not set aside for failing quickly — a fix in the next deploy must still let it through', async () => {
    queue = [item('poison', 'emp-a', { serverErrors: 5, firstServerErrorAtMs: Date.now() - 10 * 60 * 1000 })]
    server()

    await syncOfflineScans()

    expect(settled).toEqual([])
    expect(queue[0].serverErrors).toBe(6)
  })

  it('is not counted against itself when the whole server is unwell — the pass just stops', async () => {
    queue = [item('poison', 'emp-a', { serverErrors: 2, firstServerErrorAtMs: Date.now() - 2 * HOUR }), item('b1', 'emp-b')]
    server({ healthy: false })

    await syncOfflineScans()

    // A database outage fails every scan; setting them aside would turn one bad hour into a day of hand corrections.
    expect(sent()).toEqual(['poison'])
    expect(settled).toEqual([])
    expect(queue.find((q) => q.clientScanId === 'poison')?.serverErrors).toBe(2)
  })

  it('a 502 from the proxy is still an outage: the whole pass stops and nothing is counted', async () => {
    queue = [item('a1', 'emp-a'), item('b1', 'emp-b')]
    apiRequest.mockResolvedValue({ status: 502, data: null })

    await syncOfflineScans()

    expect(apiRequest).toHaveBeenCalledTimes(1)
    expect(queue.every((q) => q.serverErrors === undefined)).toBe(true)
  })
})
