import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * The independent audit of 09.12.2026 — the drain (the real offlineQueue + offlineSync over an in-memory IndexedDB) reading
 * the server's answers for the scans it now keeps, and items an older bundle queued.
 *
 * The phone deletes a queued scan's selfie once the server has answered it. That was only safe where the server stored
 * the selfie: a first deferred check-out (AUD-22) and a new tap minutes after a kept scan (RQ-08) were answered without
 * it. The server now keeps both with their own selfie, so deleting the phone's copy is right. A tap inside the five
 * minutes after an arrival (RQ-01) and an offline scan timed ahead of the server (AUD-13) are now kept, not refused:
 * «kept», never a failure report or a red banner, and never read as an exit.
 */
const h = vi.hoisted(() => ({
  answers: new Map<string, { status: number; data: unknown }>(),
  sent: [] as { body: Record<string, unknown>; token?: string }[],
  reports: [] as unknown[][],
  rejects: [] as Record<string, unknown>[],
  profiles: [] as { employeeId: string; token: string }[],
  checkOuts: [] as unknown[][],
}))

vi.mock('../api/client', () => ({
  apiRequest: async (path: string, opts: { body?: Record<string, unknown>; token?: string } = {}) => {
    if (path === '/health') return { status: 200, data: {} }
    const body = opts.body ?? {}
    h.sent.push({ body, token: opts.token })
    const answer = h.answers.get(String(body.clientScanId))
    if (!answer) throw new TypeError('Failed to fetch')
    return answer
  },
  getToken: () => 'jwt-of-emp-1',
}))
vi.mock('./jwt', () => ({ decodeJwt: () => ({ sub: 'emp-1' }) }))
vi.mock('./profiles', () => ({ listProfiles: () => h.profiles }))
vi.mock('./scanFailures', () => ({ reportFailure: (...a: unknown[]) => { h.reports.push(a) }, flushFailures: async () => {} }))
vi.mock('./offlineRejects', () => ({ addReject: (r: Record<string, unknown>) => { h.rejects.push(r) } }))
vi.mock('./todayCache', () => ({ rememberCheckOut: (...a: unknown[]) => { h.checkOuts.push(a) } }))

import { enqueueScan, orphanedScans, type QueuedScan } from './offlineQueue'
import { resetSettleBackoff, syncOfflineScans } from './offlineSync'

// ─── an in-memory IndexedDB: enough of it for offlineQueue's stores ─────────────────────────────────────────────
type Row = Record<string, unknown>
let stores = new Map<string, { keyPath: string; rows: Map<string, Row> }>()
let version = 0
function fakeIndexedDB() {
  return {
    open(_name: string, wanted: number) {
      const req: Record<string, unknown> & { onupgradeneeded?: () => void; onsuccess?: () => void } = {}
      setTimeout(() => {
        req.result = db()
        if (version < wanted) { version = wanted; req.onupgradeneeded?.() }
        req.onsuccess?.()
      }, 0)
      return req
    },
  }
}
function db() {
  return {
    objectStoreNames: { contains: (n: string) => stores.has(n) },
    createObjectStore: (n: string, o: { keyPath: string }) => { stores.set(n, { keyPath: o.keyPath, rows: new Map() }) },
    close: () => {},
    transaction: () => {
      const tx: Record<string, unknown> & { oncomplete?: () => void } = { error: null }
      let pending = 0
      let finished = false
      const settle = () => { if (pending === 0 && !finished) { finished = true; setTimeout(() => tx.oncomplete?.(), 0) } }
      const request = (run: () => unknown) => {
        const r: Record<string, unknown> & { onsuccess?: () => void } = {}
        pending++
        setTimeout(() => { r.result = run(); r.onsuccess?.(); pending--; settle() }, 0)
        return r
      }
      tx.objectStore = (n: string) => {
        const s = stores.get(n)!
        return {
          put: (v: Row) => request(() => { s.rows.set(String(v[s.keyPath]), structuredClone(v)) }),
          delete: (k: string) => request(() => { s.rows.delete(k) }),
          get: (k: string) => request(() => (s.rows.has(k) ? structuredClone(s.rows.get(k)) : undefined)),
          getAll: () => request(() => [...s.rows.values()].map((v) => structuredClone(v))),
          count: () => request(() => s.rows.size),
        }
      }
      setTimeout(settle, 0)
      return tx
    },
  }
}
const queued = () => [...(stores.get('scans')?.rows.values() ?? [])] as unknown as QueuedScan[]
const archived = (id: string) =>
  stores.get('archive')?.rows.get(id) as (Row & { outcome: string; code?: string; reason?: string; photoBase64?: string }) | undefined

const PHOTO = 'data:image/jpeg;base64,/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDA=='
const NOW = Date.parse('2026-12-09T06:00:00Z')
/** What an older bundle's scan screen queued (no lastServerTimeUtc — the field did not exist). */
function oldItem(id: string, extra: Partial<QueuedScan> = {}): QueuedScan {
  return {
    clientScanId: id, qrToken: 'tok', deviceFingerprint: 'fp', latitude: 40.4, longitude: 49.8, photoBase64: PHOTO,
    clientTimestampUtc: '2026-12-08T05:00:00.000Z', queuedAtMs: NOW - 86_400_000, employeeId: 'emp-1', ...extra,
  }
}
const CHECK_IN = { status: 200, data: { action: 'CheckIn', recordId: 'r1', checkInAtUtc: '2026-12-08T05:00:00Z' } }

/** Nothing was refused or lost: no failure report, no banner, nothing left in the queue, the day's rows untouched. */
function quietlyKept(id: string) {
  expect(h.reports).toEqual([])
  expect(h.rejects).toEqual([])
  expect(h.checkOuts).toEqual([])
  expect(queued().map((q) => q.clientScanId)).not.toContain(id)
}

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(new Date(NOW))
  stores = new Map()
  version = 0
  vi.stubGlobal('indexedDB', fakeIndexedDB())
  h.answers.clear()
  h.sent.length = 0
  h.reports.length = 0
  h.rejects.length = 0
  h.checkOuts.length = 0
  h.profiles = []
  resetSettleBackoff()
})
afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

describe('items an older bundle queued, sent by this drain', () => {
  it('are sent with clientSentAtUtc added at send and no lastServerTimeUtc; the old optional answers pass through', async () => {
    await enqueueScan(oldItem('o1', { confirmEarlyCheckOut: true, accuracy: 12, mockLocation: false }))
    h.answers.set('o1', CHECK_IN)
    await syncOfflineScans()
    const body = h.sent[0]!.body
    expect(body.clientSentAtUtc).toBe(new Date(NOW).toISOString())
    expect(body).not.toHaveProperty('lastServerTimeUtc')
    expect(body).toMatchObject({ confirmEarlyCheckOut: true, accuracy: 12, mockLocation: false, offline: true, photoBase64: PHOTO })
    expect(archived('o1')).toMatchObject({ outcome: 'sent', action: 'CheckIn' })
    expect(queued()).toEqual([])
  })

  it('a legacy item with no employeeId is sent as the signed-in person, even with another profile saved', async () => {
    h.profiles = [{ employeeId: 'emp-2', token: 'jwt-of-emp-2' }]
    await enqueueScan(oldItem('legacy', { employeeId: undefined }))
    h.answers.set('legacy', CHECK_IN)
    await syncOfflineScans()
    expect(h.sent).toHaveLength(1)
    expect(h.sent[0]!.token).toBeUndefined() // the active session's own token: emp-1
    expect(archived('legacy')).toMatchObject({ outcome: 'sent' })
  })

  it('one older than thirty days is archived expired, reported, never sent', async () => {
    await enqueueScan(oldItem('legacy-old', { employeeId: undefined, queuedAtMs: Date.parse('2026-08-09T05:00:00Z') }))
    await syncOfflineScans()
    expect(h.sent).toEqual([])
    expect(archived('legacy-old')).toMatchObject({ outcome: 'expired', photoBase64: PHOTO })
    expect(h.reports).toEqual([['OfflineExpired', undefined, '2026-12-08T05:00:00.000Z', undefined]])
  })

  it('an «unknown»-stamped item is never sent, and is listed as orphaned', async () => {
    await enqueueScan(oldItem('unk', { employeeId: 'unknown' }))
    await syncOfflineScans()
    expect(h.sent).toEqual([])
    expect(queued().map((q) => q.clientScanId)).toEqual(['unk'])
    const orphans = await orphanedScans((id) => id === 'emp-1', NOW)
    expect(orphans.waiting.map((q) => q.clientScanId)).toEqual(['unk'])
  })
})

describe('the server keeps the scan — the phone deletes its selfie, which the server now holds', () => {
  it('200 CheckOutDeferred → «sent», selfie deleted: the server keeps the first deferral with its selfie (AUD-22)', async () => {
    await enqueueScan(oldItem('d1'))
    h.answers.set('d1', { status: 200, data: { action: 'CheckOutDeferred', recordId: 'eab4bbeb-2969-44bb-8fbb-761c59c16d5d', checkInAtUtc: '2026-10-06T03:45:00Z', scanAtUtc: '2026-10-07T08:30:00Z', proposedCheckOutAtUtc: '2026-10-07T08:30:00Z' } })
    await syncOfflineScans()
    const a = archived('d1')
    expect(a).toMatchObject({ outcome: 'sent' })
    expect(a?.photoBase64).toBeUndefined()
    expect(h.reports).toEqual([])
    expect(h.checkOuts).toEqual([]) // a deferral is not a check-out the phone may close the row with
  })

  it('409 kept, a new tap minutes after a kept one → «kept», selfie deleted: the server kept this tap with its own (RQ-08)', async () => {
    await enqueueScan(oldItem('rep'))
    h.answers.set('rep', { status: 409, data: { error: 'ConfirmEarlyCheckOut', checkInAtUtc: '2026-10-06T04:00:00Z', minutes: 120, kept: true, keptScanId: 'e6b2d0d2-420b-4d09-bf9d-4459787a7f20', keptReason: 'EarlyExitUnconfirmed', scanAtUtc: '2026-10-06T04:33:00Z' } })
    await syncOfflineScans()
    const a = archived('rep')
    expect(a).toMatchObject({ outcome: 'kept', code: 'ConfirmEarlyCheckOut', reason: 'EarlyExitUnconfirmed' })
    expect(a?.photoBase64).toBeUndefined()
    quietlyKept('rep')
  })

  it('409 OutOfOrder kept → «kept», no report, no banner', async () => {
    await enqueueScan(oldItem('ooo'))
    h.answers.set('ooo', { status: 409, data: { error: 'OutOfOrder', kept: true, keptScanId: 'd190d3fa-5ff8-487e-b303-478b4b6e696a', keptReason: 'OutOfOrder', scanAtUtc: '2026-10-06T03:30:00Z' } })
    await syncOfflineScans()
    expect(archived('ooo')).toMatchObject({ outcome: 'kept', code: 'OutOfOrder' })
    quietlyKept('ooo')
  })

  it('409 TooSoonToCheckOut kept → «kept» (not «ignored»), never read as the exit (RQ-01)', async () => {
    await enqueueScan(oldItem('soon'))
    h.answers.set('soon', { status: 409, data: { error: 'TooSoonToCheckOut', minutes: 5, kept: true, keptScanId: 'a3c1f1e2-1111-4c0e-9d7a-2b9f0c4d5e6f', keptReason: 'TooSoonAfterArrival', scanAtUtc: '2026-12-08T05:03:00Z' } })
    await syncOfflineScans()
    const a = archived('soon')
    expect(a).toMatchObject({ outcome: 'kept', code: 'TooSoonToCheckOut', reason: 'TooSoonAfterArrival' })
    expect(a?.photoBase64).toBeUndefined()
    quietlyKept('soon')
  })

  it('409 OfflineTooOld kept → «kept», not «rejected»: a phone clock ahead loses no scan (AUD-13)', async () => {
    await enqueueScan(oldItem('ahead', { clientTimestampUtc: '2026-12-09T06:20:00.000Z' }))
    h.answers.set('ahead', { status: 409, data: { error: 'OfflineTooOld', kept: true, keptScanId: 'b7d2e3f4-2222-4a1b-8c9d-3e4f5a6b7c8d', keptReason: 'ClockAhead', scanAtUtc: '2026-12-09T06:00:00Z' } })
    await syncOfflineScans()
    const a = archived('ahead')
    expect(a).toMatchObject({ outcome: 'kept', code: 'OfflineTooOld', reason: 'ClockAhead' })
    expect(a?.photoBase64).toBeUndefined()
    quietlyKept('ahead')
  })

  it('its resend answered by the ledger (AlreadyRecorded, KeptForReview) → «kept» too', async () => {
    await enqueueScan(oldItem('again'))
    h.answers.set('again', { status: 200, data: { action: 'AlreadyRecorded', alreadyProcessed: true, recordedAction: 'KeptForReview', recordedAtUtc: '2026-12-08T05:03:00Z' } })
    await syncOfflineScans()
    expect(archived('again')).toMatchObject({ outcome: 'kept', code: 'AlreadyRecorded' })
    quietlyKept('again')
  })

  it('the control: the 400 OfflineTooOld of a scan past the thirty days is still a refusal, reported', async () => {
    await enqueueScan(oldItem('old'))
    h.answers.set('old', { status: 400, data: { error: 'OfflineTooOld' } })
    await syncOfflineScans()
    expect(archived('old')).toMatchObject({ outcome: 'rejected', code: 'OfflineTooOld' })
    expect(h.rejects).toEqual([expect.objectContaining({ kind: 'OfflineRejected', code: 'OfflineTooOld' })])
  })
})
