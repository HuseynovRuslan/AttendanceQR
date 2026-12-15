import { beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * The drain rules, exercised against the REAL syncOfflineScans with the network and the queue
 * mocked. Each rule guards the same promise: a tap the employee saw turn green is either recorded
 * exactly once on the server, or its loss is loud — never silent, never doubled.
 */
const apiRequest = vi.fn()
vi.mock('../api/client', () => ({
  apiRequest: (...a: unknown[]) => apiRequest(...a),
  getToken: () => 'jwt',
}))
vi.mock('./jwt', () => ({ decodeJwt: () => ({ sub: 'emp-1' }) }))

// «Left the queue» — every scan now leaves through settleScan, into the archive; the second argument
// is the verdict it is kept with. Nothing is deleted.
const removeScan = vi.fn(async (_id: string, _outcome?: unknown) => {})
const queue: unknown[] = []
vi.mock('./offlineQueue', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./offlineQueue')>()),
  allScans: async () => queue,
  scansFor: async () => queue,
  settleScan: (i: { clientScanId: string }, o: unknown) => removeScan(i.clientScanId, o),
}))

const reportFailure = vi.fn()
vi.mock('./scanFailures', () => ({
  reportFailure: (...a: unknown[]) => reportFailure(...a),
  flushFailures: async () => {},
}))
const addReject = vi.fn()
vi.mock('./offlineRejects', () => ({ addReject: (...a: unknown[]) => addReject(...a) }))

import { syncOfflineScans } from './offlineSync'

function item(id: string) {
  return {
    clientScanId: id,
    qrToken: 't',
    deviceFingerprint: 'fp',
    latitude: 40,
    longitude: 49,
    clientTimestampUtc: new Date().toISOString(),
    queuedAtMs: Date.now(),
    employeeId: 'emp-1',
  }
}

beforeEach(() => {
  vi.clearAllMocks()
  queue.length = 0
})

describe('draining the offline queue', () => {
  it('keeps everything and stops when the server is still down (502)', async () => {
    queue.push(item('a'), item('b'))
    apiRequest.mockResolvedValue({ status: 502, data: null })
    await syncOfflineScans()
    // One attempt, then stop — item b is not even tried, and NOTHING is removed or reported lost.
    expect(apiRequest).toHaveBeenCalledTimes(1)
    expect(removeScan).not.toHaveBeenCalled()
    expect(addReject).not.toHaveBeenCalled()
  })

  it('replays oldest-first and removes each item the server confirms', async () => {
    queue.push(item('first'), item('second'))
    apiRequest.mockResolvedValue({ status: 200, data: { action: 'CheckIn' } })
    await syncOfflineScans()
    expect(removeScan.mock.calls.map((c) => c[0])).toEqual(['first', 'second'])
  })

  it('treats "AlreadyRecorded" as success — the response-was-lost case must not double-record', async () => {
    // The server saw this clientScanId before (the original response never arrived). It answers 200
    // AlreadyRecorded; the item must leave the queue with no red banner anywhere.
    queue.push(item('lost-response'))
    apiRequest.mockResolvedValue({ status: 200, data: { action: 'AlreadyRecorded', alreadyProcessed: true } })
    await syncOfflineScans()
    expect(removeScan).toHaveBeenCalledWith('lost-response', expect.anything())
    expect(addReject).not.toHaveBeenCalled()
    expect(reportFailure).not.toHaveBeenCalled()
  })

  it('archives a lost-response scan as recorded — as what the server says it was, when it says', async () => {
    // The live send reached the server; its answer did not reach the phone, which queued the scan under the same
    // clientScanId. The replay is answered from the server's ledger. It is a recorded scan: archived as sent — not
    // refused, not kept in the queue to be sent again. recordedAction/recordedAtUtc are optional, newer servers' words.
    queue.push(item('as-is'), item('with-details'))
    apiRequest
      .mockResolvedValueOnce({ status: 200, data: { action: 'AlreadyRecorded', alreadyProcessed: true } })
      .mockResolvedValueOnce({
        status: 200,
        data: { action: 'AlreadyRecorded', alreadyProcessed: true, recordedAction: 'CheckOut', recordedAtUtc: '2026-12-04T14:00:00Z' },
      })
    await syncOfflineScans()
    expect(apiRequest.mock.calls.map((c) => (c[1] as { body: { clientScanId: string } }).body.clientScanId))
      .toEqual(['as-is', 'with-details'])
    expect(removeScan.mock.calls).toEqual([
      ['as-is', { outcome: 'sent', action: undefined }],
      ['with-details', { outcome: 'sent', action: 'CheckOut' }],
    ])
    expect(addReject).not.toHaveBeenCalled()
    expect(reportFailure).not.toHaveBeenCalled()
  })

  it('archives a scan the server KEPT for a person as kept — no report, no banner, nothing lost (08.12.2026)', async () => {
    // The server could not decide what the scan meant and kept it as it came (KeptScan). Beside `kept` it still sends the
    // code an older phone reads — which this phone used to file in silence as «already recorded» («AlreadyCompleted»,
    // «ConfirmEarlyCheckOut») or report as lost («OutOfOrder»). Neither is true now: the admin has the scan.
    queue.push(item('after-day'), item('early-exit'), item('before-arrival'))
    apiRequest
      .mockResolvedValueOnce({ status: 409, data: { error: 'AlreadyCompleted', kept: true, keptScanId: 'k1', keptReason: 'AfterDayClosed' } })
      .mockResolvedValueOnce({ status: 409, data: { error: 'ConfirmEarlyCheckOut', kept: true, keptReason: 'EarlyExitUnconfirmed' } })
      .mockResolvedValueOnce({ status: 409, data: { error: 'OutOfOrder', kept: true, keptReason: 'OutOfOrder' } })
    await syncOfflineScans()
    expect(removeScan.mock.calls).toEqual([
      ['after-day', { outcome: 'kept', code: 'AlreadyCompleted', reason: 'AfterDayClosed' }],
      ['early-exit', { outcome: 'kept', code: 'ConfirmEarlyCheckOut', reason: 'EarlyExitUnconfirmed' }],
      ['before-arrival', { outcome: 'kept', code: 'OutOfOrder', reason: 'OutOfOrder' }],
    ])
    expect(reportFailure).not.toHaveBeenCalled()
    expect(addReject).not.toHaveBeenCalled()
  })

  it('archives the ledger\'s «recorded» for a scan kept on an earlier send as kept too', async () => {
    queue.push(item('kept-before'))
    apiRequest.mockResolvedValue({
      status: 200, data: { action: 'AlreadyRecorded', alreadyProcessed: true, recordedAction: 'KeptForReview' },
    })
    await syncOfflineScans()
    expect(removeScan).toHaveBeenCalledWith('kept-before', { outcome: 'kept', code: 'AlreadyRecorded' })
    expect(reportFailure).not.toHaveBeenCalled()
  })

  it('still files a true duplicate (no kept) as «already recorded», as before', async () => {
    queue.push(item('double-tap'))
    apiRequest.mockResolvedValue({ status: 409, data: { error: 'AlreadyCompleted' } })
    await syncOfflineScans()
    expect(removeScan).toHaveBeenCalledWith('double-tap', { outcome: 'ignored', code: 'AlreadyCompleted' })
    expect(reportFailure).not.toHaveBeenCalled()
  })

  it('keeps a scan the server is still busy with (503 ScanBusy) and sends it again under the same id', async () => {
    // Another scan of the same person was still being written. Not a verdict: the scan stays queued.
    queue.push(item('busy'))
    apiRequest.mockResolvedValueOnce({ status: 503, data: { error: 'ScanBusy' } })
    await syncOfflineScans()
    expect(removeScan).not.toHaveBeenCalled()
    expect(addReject).not.toHaveBeenCalled()

    apiRequest.mockResolvedValueOnce({ status: 200, data: { action: 'CheckIn' } })
    await syncOfflineScans()
    expect(apiRequest.mock.calls.map((c) => (c[1] as { body: { clientScanId: string } }).body.clientScanId))
      .toEqual(['busy', 'busy'])
    expect(removeScan).toHaveBeenCalledWith('busy', { outcome: 'sent', action: 'CheckIn' })
  })

  it('archives a scan whose id belongs to another scan (409 ClientScanIdConflict) as refused, and says so', async () => {
    // Nothing was recorded for it, and no resend can change that — a definitive refusal like any other.
    queue.push(item('conflict'))
    apiRequest.mockResolvedValue({ status: 409, data: { error: 'ClientScanIdConflict' } })
    await syncOfflineScans()
    expect(removeScan).toHaveBeenCalledWith('conflict', { outcome: 'rejected', code: 'ClientScanIdConflict' })
    expect(reportFailure).toHaveBeenCalled()
    expect(addReject).toHaveBeenCalledWith(expect.objectContaining({ kind: 'OfflineRejected', code: 'ClientScanIdConflict' }))
  })

  it('drops a definitive rejection LOUDLY — removed, but reported to the employee and the admin', async () => {
    queue.push(item('refused'))
    apiRequest.mockResolvedValue({ status: 409, data: { error: 'DeviceMismatch' } })
    await syncOfflineScans()
    expect(removeScan).toHaveBeenCalledWith('refused', expect.anything())
    expect(reportFailure).toHaveBeenCalled()
    expect(addReject).toHaveBeenCalledWith(expect.objectContaining({ code: 'DeviceMismatch' }))
  })

  it('drops an ordinary "already done today" answer without raising an alarm', async () => {
    queue.push(item('dup'))
    apiRequest.mockResolvedValue({ status: 409, data: { error: 'AlreadyCompleted' } })
    await syncOfflineScans()
    expect(removeScan).toHaveBeenCalledWith('dup', expect.anything())
    expect(addReject).not.toHaveBeenCalled()
  })

  it('drops a morning retry the server ignored without raising an alarm', async () => {
    // «Did it work?» — a second tap minutes after arriving, queued with no signal. The server keeps the
    // check-in and ignores the retry (ConfirmEarlyCheckOut); that is the outcome the person wanted,
    // and a red «your day was lost» banner over it would be a lie of its own.
    queue.push(item('retry'))
    apiRequest.mockResolvedValue({ status: 409, data: { error: 'ConfirmEarlyCheckOut' } })
    await syncOfflineScans()
    expect(removeScan).toHaveBeenCalledWith('retry', expect.anything())
    expect(addReject).not.toHaveBeenCalled()
    expect(reportFailure).not.toHaveBeenCalled()
  })

  it("sends the employee's «bəli, çıxıram» with a queued early exit, and nothing when there was none", async () => {
    queue.push({ ...item('out'), confirmEarlyCheckOut: true }, item('plain'))
    apiRequest.mockResolvedValue({ status: 200, data: { action: 'CheckOut' } })
    await syncOfflineScans()
    const bodies = apiRequest.mock.calls.map((c) => (c[1] as { body: Record<string, unknown> }).body)
    expect(bodies[0]).toMatchObject({ clientScanId: 'out', confirmEarlyCheckOut: true, offline: true })
    expect(bodies[1]).not.toHaveProperty('confirmEarlyCheckOut')
  })

  it("replays the employee's answer to the long-session question with the queued scan (audit P1-B)", async () => {
    // «Elastik qrafik»: asked online, answered, and then the line dropped, so the scan went to the queue. This server
    // does what the real one does — a long session with no answer is asked again, and nobody can answer a replay:
    // the scan used to come back ConfirmLongSession and was archived as refused.
    queue.push({ ...item('close'), longSession: 'close' }, { ...item('new'), longSession: 'new' })
    apiRequest.mockImplementation(async (_path: string, o: { body: Record<string, unknown> }) => (o.body.longSession
      ? { status: 200, data: { action: o.body.longSession === 'close' ? 'CheckOut' : 'CheckIn' } }
      : { status: 409, data: { error: 'ConfirmLongSession' } }))
    await syncOfflineScans()
    const bodies = apiRequest.mock.calls.map((c) => (c[1] as { body: Record<string, unknown> }).body)
    expect(bodies[0]).toMatchObject({ clientScanId: 'close', longSession: 'close', offline: true })
    expect(bodies[1]).toMatchObject({ clientScanId: 'new', longSession: 'new', offline: true })
    expect(removeScan).toHaveBeenCalledWith('close', { outcome: 'sent', action: 'CheckOut' })
    expect(removeScan).toHaveBeenCalledWith('new', { outcome: 'sent', action: 'CheckIn' })
    expect(addReject).not.toHaveBeenCalled()
    expect(reportFailure).not.toHaveBeenCalled()
  })

  it('sends a kept exit with the reason its selfie is missing — and never a reason beside a photo («çıxış selfisi»)', async () => {
    queue.push(
      { ...item('no-photo'), photoMissingReason: 'denied' },
      { ...item('photo'), photoBase64: 'data:image/jpeg;base64,AA', photoMissingReason: 'timeout' },
    )
    apiRequest.mockResolvedValue({ status: 200, data: { action: 'CheckOut' } })
    await syncOfflineScans()
    const bodies = apiRequest.mock.calls.map((c) => (c[1] as { body: Record<string, unknown> }).body)
    expect(bodies[0]).toMatchObject({ clientScanId: 'no-photo', photoMissingReason: 'denied', offline: true })
    expect(bodies[0]).not.toHaveProperty('photoBase64')
    expect(bodies[1]).toMatchObject({ clientScanId: 'photo', photoBase64: 'data:image/jpeg;base64,AA' })
    expect(bodies[1]).not.toHaveProperty('photoMissingReason')
  })

  it('replays a scan queued before the answer was kept exactly as it always did', async () => {
    const legacy = item('legacy')
    queue.push(legacy)
    apiRequest.mockResolvedValue({ status: 200, data: { action: 'CheckIn' } })
    await syncOfflineScans()
    expect((apiRequest.mock.calls[0][1] as { body: unknown }).body).toEqual({
      qrToken: 't', deviceFingerprint: 'fp', latitude: 40, longitude: 49,
      clientScanId: 'legacy', clientTimestampUtc: legacy.clientTimestampUtc, offline: true,
      // SEC-003: the phone's clock as it sends goes with every replay, the old ones too — it only marks, never refuses.
      clientSentAtUtc: expect.any(String),
    })
  })

  it('SEC-003: sends the phone clock at send time and the server time seen before the tap', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    try {
      vi.setSystemTime(new Date('2026-12-07T10:00:00Z'))
      queue.push({ ...item('dated'), clientTimestampUtc: '2026-12-05T04:55:00.000Z', lastServerTimeUtc: '2026-12-06T18:00:00.000Z' })
      apiRequest.mockResolvedValue({ status: 200, data: { action: 'CheckIn' } })
      await syncOfflineScans()
      const body = (apiRequest.mock.calls[0][1] as { body: Record<string, unknown> }).body
      // The record time is still the phone's — nothing about it changes; the two new fields sit beside it.
      expect(body.clientTimestampUtc).toBe('2026-12-05T04:55:00.000Z')
      expect(body.clientSentAtUtc).toBe('2026-12-07T10:00:00.000Z')
      expect(body.lastServerTimeUtc).toBe('2026-12-06T18:00:00.000Z')
      expect(body.offline).toBe(true)
    } finally {
      vi.useRealTimers()
    }
  })

  it('SEC-003: sends no lastServerTimeUtc for a phone that had never reached the server', async () => {
    queue.push(item('fresh'))
    apiRequest.mockResolvedValue({ status: 200, data: { action: 'CheckIn' } })
    await syncOfflineScans()
    const body = (apiRequest.mock.calls[0][1] as { body: Record<string, unknown> }).body
    expect('lastServerTimeUtc' in body).toBe(false)
  })

  it('keeps every scan: a sent one is archived as sent, a refused one with its reason', async () => {
    // The owner, 2026-09-18: an offline scan is never deleted. It leaves the queue into the archive.
    queue.push(item('ok'), item('no'))
    apiRequest
      .mockResolvedValueOnce({ status: 200, data: { action: 'CheckOut' } })
      .mockResolvedValueOnce({ status: 409, data: { error: 'SomethingDefinitive' } })
    await syncOfflineScans()
    expect(removeScan).toHaveBeenCalledWith('ok', { outcome: 'sent', action: 'CheckOut' })
    expect(removeScan).toHaveBeenCalledWith('no', { outcome: 'rejected', code: 'SomethingDefinitive' })
  })

  it('keeps the queue when the network drops mid-drain', async () => {
    queue.push(item('a'), item('b'))
    apiRequest.mockRejectedValue(new TypeError('fetch failed'))
    await syncOfflineScans()
    expect(removeScan).not.toHaveBeenCalled()
  })
})
