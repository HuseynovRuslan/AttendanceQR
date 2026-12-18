// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * A night closed by the drain, and the rows the phone keeps (Faza 1.1 review, SHOULD-FIX A).
 *
 * The phone keeps last night's row for the night card with no signal (lib/todayCache). Only a check-out the scan screen
 * was told of live closed it there. An exit saved offline and sent later by the background drain left it open, so the
 * phone went on reading a night that was over: «🌙 Gecə növbəsi · Çıxış et», no selfie, and the server recorded a
 * CHECK-IN with no arrival photo.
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
vi.mock('./offlineQueue', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./offlineQueue')>()),
  allScans: async () => [...queue],
  scansFor: async () => [...queue],
  settleScan: async (i: { clientScanId: string }) => { queue.splice(queue.findIndex((s) => s.clientScanId === i.clientScanId), 1) },
}))
vi.mock('./scanFailures', () => ({ reportFailure: () => {}, flushFailures: async () => {} }))
vi.mock('./offlineRejects', () => ({ addReject: () => {} }))

import { syncOfflineScans } from './offlineSync'
import { knownDayFacts, rememberRecords } from './todayCache'

const IN = '2026-12-04T14:00:00.000Z' // 18:00 on the 4th
const EXIT = '2026-12-04T22:00:00.000Z' // 02:00 on the 5th
const exitTap = () => ({
  clientScanId: 'x1', qrToken: 't', deviceFingerprint: 'fp', latitude: 40, longitude: 49,
  clientTimestampUtc: EXIT, queuedAtMs: Date.parse(EXIT), employeeId: 'emp-1',
})

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(new Date('2026-12-05T05:00:00Z')) // 09:00
  localStorage.clear()
  apiRequest.mockReset()
  queue.length = 0
  rememberRecords('emp-1', [{ recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: IN, checkOutAtUtc: null } as never], 'all')
})

describe('a check-out the drain delivers', () => {
  it('closes the row the phone kept — as the server recorded it', async () => {
    queue.push(exitTap())
    apiRequest.mockResolvedValue({ status: 200, data: { action: 'CheckOut', recordId: 'r1', checkInAtUtc: IN, checkOutAtUtc: EXIT } })
    await syncOfflineScans()

    expect(knownDayFacts('emp-1')?.records).toEqual([expect.objectContaining({ recordId: 'r1', checkOutAtUtc: EXIT })])
  })

  it('closes it too when the server already had it (AlreadyRecorded), by the time it says it was recorded', async () => {
    queue.push(exitTap())
    apiRequest.mockResolvedValue({ status: 200, data: { action: 'AlreadyRecorded', recordedAction: 'CheckOut', recordedAtUtc: EXIT } })
    await syncOfflineScans()

    expect(knownDayFacts('emp-1')?.records[0]?.checkOutAtUtc).toBe(EXIT)
  })

  it('an arrival delivered leaves the kept rows as they were — the control', async () => {
    queue.push({ ...exitTap(), clientScanId: 'a1' })
    apiRequest.mockResolvedValue({ status: 200, data: { action: 'CheckIn', recordId: 'r2', checkInAtUtc: EXIT } })
    await syncOfflineScans()

    expect(knownDayFacts('emp-1')?.records[0]?.checkOutAtUtc).toBeNull()
  })
})
