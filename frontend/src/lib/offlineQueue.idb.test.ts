import { afterEach, describe, expect, it, vi } from 'vitest'
import { enqueueScan, OPEN_DB_MS, scansFor, settleScan, type QueuedScan } from './offlineQueue'

/**
 * The offline queue on an engine that does not answer (audit P2-g).
 *
 * Saving a scan the server could not be asked about is the last thing the scan screen does before its card — and the
 * first, through the queue-first check, before the scan is even sent. An IndexedDB open that never answered, or a
 * write the engine aborted without a word to anybody listening for `complete` and `error`, left that await pending for
 * good: «Yoxlanılır…» with nothing saved. Both now end, and the callers already know what to do with a failure.
 */
const item: QueuedScan = {
  clientScanId: 'c1', qrToken: 't', deviceFingerprint: 'd1', latitude: 40.4, longitude: 49.8,
  clientTimestampUtc: '2026-12-04T05:00:00.000Z', queuedAtMs: 0, employeeId: 'e1',
}

interface FakeRequest {
  result?: unknown
  error?: unknown
  onsuccess?: () => void
  onerror?: () => void
  onupgradeneeded?: () => void
}

/** indexedDB.open answering with `db` — or never, for `db === null`. */
function idb(db: unknown | null) {
  const req: FakeRequest = {}
  vi.stubGlobal('indexedDB', {
    open: () => {
      if (db !== null) setTimeout(() => { req.result = db; req.onsuccess?.() }, 0)
      return req
    },
  })
  return req
}

/** A database whose every write transaction is aborted at commit, as a full phone aborts one. */
function fullPhone() {
  const close = vi.fn()
  const db = {
    close,
    transaction: () => {
      const tx: Record<string, unknown> & { onabort?: () => void } = {
        error: null,
        objectStore: () => ({ put: () => {}, delete: () => {} }),
      }
      setTimeout(() => {
        tx.error = new DOMException('The quota has been exceeded.', 'QuotaExceededError')
        tx.onabort?.()
      }, 0)
      return tx
    },
  }
  return { db, close }
}

afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

describe('an IndexedDB open that never answers', () => {
  it('is given up after OPEN_DB_MS — the queue read fails instead of waiting for good', async () => {
    vi.useFakeTimers()
    idb(null)
    const seen: { outcome?: string } = {}
    void scansFor('e1').then(() => { seen.outcome = 'answered' }, (err: { name?: string }) => { seen.outcome = err.name })

    await vi.advanceTimersByTimeAsync(OPEN_DB_MS - 1)
    expect(seen.outcome).toBeUndefined()

    await vi.advanceTimersByTimeAsync(1)
    expect(seen.outcome).toBe('TimeoutError')
  })

  it('closes a connection that arrives after its caller gave up, and writes nothing through it', async () => {
    vi.useFakeTimers()
    const req = idb(null)
    const saved = enqueueScan(item).then(() => 'saved', (err: { name?: string }) => err.name)
    // Saving a tap asks twice (below), so its caller gives up after the second wait.
    await vi.advanceTimersByTimeAsync(2 * OPEN_DB_MS)
    expect(await saved).toBe('TimeoutError')

    const db = { close: vi.fn(), transaction: vi.fn() }
    req.result = db
    req.onsuccess?.()

    expect(db.close).toHaveBeenCalledTimes(1)
    expect(db.transaction).not.toHaveBeenCalled()
  })
})

describe('saving a tap when the open times out (Faza 1.1)', () => {
  it('asks once more — an engine that hung on its first open usually answers the next — and the tap is saved', async () => {
    vi.useFakeTimers()
    const put = vi.fn()
    const db = {
      close: () => {},
      transaction: () => {
        const tx: Record<string, unknown> & { oncomplete?: () => void } = { objectStore: () => ({ put }) }
        setTimeout(() => tx.oncomplete?.(), 0)
        return tx
      },
    }
    let opens = 0
    vi.stubGlobal('indexedDB', {
      open: () => {
        const req: FakeRequest = {}
        // The first open never answers; the second does.
        if (++opens > 1) setTimeout(() => { req.result = db; req.onsuccess?.() }, 0)
        return req
      },
    })
    const saved = enqueueScan(item).then(() => 'saved', (err: { name?: string }) => err.name)

    await vi.advanceTimersByTimeAsync(OPEN_DB_MS + 10)
    expect(await saved).toBe('saved')
    expect(opens).toBe(2)
    expect(put).toHaveBeenCalledWith(item)
  })

  it('a read is not asked twice: the queue-first check has a budget of its own to keep', async () => {
    vi.useFakeTimers()
    let opens = 0
    vi.stubGlobal('indexedDB', { open: () => { opens++; return {} } })
    const read = scansFor('e1').then(() => 'read', (err: { name?: string }) => err.name)

    await vi.advanceTimersByTimeAsync(OPEN_DB_MS)
    expect(await read).toBe('TimeoutError')
    expect(opens).toBe(1)
  })
})

describe('a write the engine aborts', () => {
  it('saving a scan fails with the reason instead of waiting for good', async () => {
    const { db } = fullPhone()
    idb(db)

    await expect(enqueueScan(item)).rejects.toMatchObject({ name: 'QuotaExceededError' })
  })

  it('so does settling one', async () => {
    const { db } = fullPhone()
    idb(db)

    await expect(settleScan(item, { outcome: 'sent' })).rejects.toMatchObject({ name: 'QuotaExceededError' })
  })
})
