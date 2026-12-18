import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * The queued-scan drain on a phone that holds two accounts, A and B — with the REAL api/client and the real saved
 * profiles, so what is checked is the token that actually reaches the network, not which option a mock was given.
 * Only the queue's storage (IndexedDB), the failure reports, the reject banner and the day cache are stand-ins.
 * Synthetic people and tokens; nothing leaves the machine.
 */

const spies = vi.hoisted(() => ({
  reportFailure: vi.fn(),
  addReject: vi.fn(),
  rememberCheckOut: vi.fn(),
}))

interface Item {
  clientScanId: string
  qrToken: string
  deviceFingerprint: string
  latitude: number
  longitude: number
  clientTimestampUtc: string
  queuedAtMs: number
  employeeId?: string
}

/** The queue as the phone holds it, and the archive a scan moves into once it has an answer (or expires). */
const store = vi.hoisted(() => ({
  queue: [] as Item[],
  archive: [] as (Item & { outcome: string })[],
  /** Scans the archive refuses to take (the phone's storage full). */
  archiveFull: new Set<string>(),
}))

vi.mock('./offlineQueue', async (importOriginal) => {
  const real = await importOriginal<typeof import('./offlineQueue')>()
  return {
    ...real,
    allScans: async () => [...store.queue],
    // The real ownership rule (mayReplay), over the stand-in storage.
    scansFor: async (employeeId: string | null) => store.queue.filter((s) => real.mayReplay(s, employeeId)),
    settleScan: async (item: Item, result: { outcome: string }) => {
      if (store.archiveFull.has(item.clientScanId)) throw new Error('QuotaExceededError')
      store.queue = store.queue.filter((q) => q.clientScanId !== item.clientScanId)
      store.archive.push({ ...item, outcome: result.outcome })
    },
  }
})
vi.mock('./scanFailures', () => ({ reportFailure: spies.reportFailure, flushFailures: async () => {} }))
vi.mock('./offlineRejects', () => ({ addReject: spies.addReject }))
vi.mock('./todayCache', () => ({ rememberCheckOut: spies.rememberCheckOut }))

import { getToken, setToken, setUnauthorizedHandler } from '../api/client'
import { decodeJwt } from './jwt'
import { listProfiles } from './profiles'
import { syncOfflineScans } from './offlineSync'

function memoryStorage(): Storage {
  const m = new Map<string, string>()
  return {
    get length() { return m.size },
    clear: () => m.clear(),
    getItem: (k) => (m.has(k) ? m.get(k)! : null),
    key: (i) => [...m.keys()][i] ?? null,
    removeItem: (k) => { m.delete(k) },
    setItem: (k, v) => { m.set(k, String(v)) },
  }
}

function jwt(sub: string): string {
  const b64 = (o: object) => btoa(JSON.stringify(o)).replace(/=+$/, '').replace(/\+/g, '-').replace(/\//g, '_')
  return `${b64({ alg: 'HS256' })}.${b64({ sub, role: 'Employee' })}.sig`
}

const A = 'emp-a'
const B = 'emp-b'
const TOK_A = jwt(A)
const TOK_B = jwt(B)
const DAY = 24 * 60 * 60 * 1000

function saveProfiles(...owners: string[]) {
  const rows = owners.map((o, i) => ({ employeeId: o, name: o, token: jwt(o), addedAtMs: i }))
  localStorage.setItem('attendanceqr.profiles', JSON.stringify(rows))
}

function scan(id: string, employeeId: string | undefined, ageMs = 60_000): Item {
  const at = Date.now() - ageMs
  return {
    clientScanId: id, qrToken: 'poster', deviceFingerprint: 'fp', latitude: 40.4, longitude: 49.8,
    clientTimestampUtc: new Date(at).toISOString(), queuedAtMs: at,
    ...(employeeId !== undefined ? { employeeId } : {}),
  }
}

/** One scan request as it reached the network: which scan, with whose token. */
interface Wire { clientScanId: string; as: string | null; status: number }
let wire: Wire[] = []
let sessionsEnded = 0
/** The server: answers each scan request; may also act while the request is on the wire (an account switch). */
let server: (req: { clientScanId: string; token: string | null }) => { status: number; data?: unknown } | 'drop'

beforeEach(() => {
  vi.stubGlobal('localStorage', memoryStorage())
  vi.stubGlobal('sessionStorage', memoryStorage())
  vi.stubGlobal('window', { location: { pathname: '/', set href(_v: string) { /* not followed */ } } })
  store.queue = []
  store.archive = []
  store.archiveFull = new Set()
  wire = []
  spies.reportFailure.mockReset()
  spies.addReject.mockReset()
  spies.rememberCheckOut.mockReset()
  server = () => ({ status: 200, data: { action: 'CheckIn' } })
  // AuthContext's handler: it changes nothing unless the active session ended, and never edits the saved list. Here
  // it only counts the sessions ended, which must stay at zero while B is the one signed in.
  sessionsEnded = 0
  setUnauthorizedHandler((_dead, sessionEnded) => {
    if (sessionEnded) sessionsEnded++
  })
  vi.stubGlobal('fetch', vi.fn(async (url: string, init: { headers: Record<string, string>; body?: string }) => {
    if (url.endsWith('/health')) return { status: 200, text: async () => '' }
    const token = init.headers.Authorization?.replace('Bearer ', '') ?? null
    const body = JSON.parse(init.body ?? '{}') as { clientScanId: string }
    const answer = server({ clientScanId: body.clientScanId, token })
    if (answer === 'drop') throw new TypeError('Failed to fetch')
    wire.push({ clientScanId: body.clientScanId, as: token ? decodeJwt(token)?.sub ?? null : null, status: answer.status })
    return { status: answer.status, text: async () => JSON.stringify(answer.data ?? {}) }
  }))
})
afterEach(() => vi.unstubAllGlobals())

const queued = () => store.queue.map((q) => q.clientScanId)
const archived = () => store.archive.map((q) => `${q.clientScanId}:${q.outcome}`)

describe('1. A scans with no signal, then the phone switches to B', () => {
  it('A’s scan goes with A’s own saved token — never B’s', async () => {
    store.queue = [scan('a1', A)]
    saveProfiles(A, B)
    setToken(TOK_B)

    await syncOfflineScans()

    expect(wire).toEqual([{ clientScanId: 'a1', as: A, status: 200 }])
    expect(archived()).toEqual(['a1:sent'])
  })

  it('with no token for A left on the phone, A’s scan is held — not sent as B, not deleted', async () => {
    store.queue = [scan('a1', A)]
    saveProfiles(B)
    setToken(TOK_B)

    await syncOfflineScans()

    expect(wire).toEqual([])
    expect(queued()).toEqual(['a1'])
    expect(store.archive).toEqual([])
    expect(spies.reportFailure).not.toHaveBeenCalled()
  })
})

describe('2. the switch happens while A’s scans are being sent', () => {
  it('the next scan still goes with A’s token, chosen as it leaves', async () => {
    store.queue = [scan('a1', A), scan('a2', A)]
    saveProfiles(A, B)
    setToken(TOK_A)
    server = ({ clientScanId }) => {
      if (clientScanId === 'a1') setToken(TOK_B) // the switch, mid-request
      return { status: 200, data: { action: 'CheckIn' } }
    }

    await syncOfflineScans()

    expect(wire.map((w) => `${w.clientScanId}:${w.as}`)).toEqual(['a1:emp-a', 'a2:emp-a'])
    expect(getToken()).toBe(TOK_B)
  })

  it('A signed out in the middle (no token for A left): the rest of A’s scans stay queued', async () => {
    store.queue = [scan('a1', A), scan('a2', A)]
    saveProfiles(A, B)
    setToken(TOK_A)
    server = ({ clientScanId }) => {
      if (clientScanId === 'a1') {
        setToken(TOK_B)
        saveProfiles(B)
      }
      return { status: 200, data: { action: 'CheckIn' } }
    }

    await syncOfflineScans()

    expect(wire.map((w) => w.clientScanId)).toEqual(['a1'])
    expect(queued()).toEqual(['a2'])
    expect(archived()).toEqual(['a1:sent'])
  })

  it('A’s late check-out answer is written into A’s day, not into B’s', async () => {
    store.queue = [scan('a1', A)]
    saveProfiles(A, B)
    setToken(TOK_A)
    server = () => {
      setToken(TOK_B)
      return { status: 200, data: { action: 'CheckOut', recordId: 'r-a', checkOutAtUtc: '2026-12-16T15:00:00Z' } }
    }

    await syncOfflineScans()

    expect(spies.rememberCheckOut).toHaveBeenCalledTimes(1)
    expect(spies.rememberCheckOut.mock.calls[0][0]).toBe(A)
  })
})

describe('3. A and B both have scans waiting', () => {
  it('a refreshed tab waits for the other tab to settle its row before reading the shared queue', async () => {
    store.queue = [scan('a1', A), scan('b1', B)]
    saveProfiles(A, B)
    setToken(TOK_A)
    let unlock!: () => void
    const held = new Promise<void>(resolve => { unlock = resolve })
    const request = vi.fn(async (_key: string, work: () => Promise<void>) => {
      await held
      await work()
    })
    vi.stubGlobal('navigator', { onLine: true, locks: { request } })
    const pass = syncOfflineScans()
    expect(request).toHaveBeenCalledWith('attendanceqr:scans', expect.any(Function))
    // The first tab finished a1 and switched accounts while this tab was waiting.
    store.queue.shift()
    setToken(TOK_B)
    unlock()
    await pass
    expect(wire).toEqual([{ clientScanId: 'b1', as: B, status: 200 }])
    expect(queued()).toEqual([])
  })

  it('each goes with its own token — the signed-in one first', async () => {
    store.queue = [scan('a1', A), scan('b1', B), scan('a2', A)]
    saveProfiles(A, B)
    setToken(TOK_B)

    await syncOfflineScans()

    expect(wire.map((w) => `${w.clientScanId}:${w.as}`)).toEqual(['b1:emp-b', 'a1:emp-a', 'a2:emp-a'])
    expect(queued()).toEqual([])
  })
})

describe('4. A’s token is refused (401) while B is signed in', () => {
  it('A’s scans stay queued, B stays signed in, and the saved list is left as it is', async () => {
    store.queue = [scan('a1', A), scan('b1', B)]
    saveProfiles(A, B)
    setToken(TOK_B)
    server = ({ token }) => (token === TOK_A ? { status: 401, data: {} } : { status: 200, data: { action: 'CheckIn' } })

    await syncOfflineScans()

    expect(getToken()).toBe(TOK_B)
    expect(sessionsEnded).toBe(0)
    expect(queued()).toEqual(['a1'])
    expect(archived()).toEqual(['b1:sent'])
    expect(listProfiles().map((p) => p.employeeId)).toEqual([A, B])
    expect(spies.reportFailure).not.toHaveBeenCalled()
  })

  it('a late 401 for A, answered after the switch to B, does not end B’s session', async () => {
    store.queue = [scan('a1', A)]
    saveProfiles(A, B)
    setToken(TOK_A)
    server = () => {
      setToken(TOK_B)
      return { status: 401, data: {} }
    }

    await syncOfflineScans()

    expect(getToken()).toBe(TOK_B)
    expect(sessionsEnded).toBe(0)
    expect(queued()).toEqual(['a1'])
    expect(listProfiles().map((p) => p.employeeId)).toEqual([A, B])
  })
})

describe('5. A’s profile was removed from the phone', () => {
  it('A’s fresh scan is held: not sent, not deleted, nothing reported', async () => {
    store.queue = [scan('a1', A)]
    saveProfiles(B)
    setToken(TOK_B)

    await syncOfflineScans()
    await syncOfflineScans()

    expect(wire).toEqual([])
    expect(queued()).toEqual(['a1'])
    expect(spies.reportFailure).not.toHaveBeenCalled()
    expect(spies.addReject).not.toHaveBeenCalled()
  })

  it('past thirty days it moves to the archive (kept, not deleted) — with no report filed under B', async () => {
    store.queue = [scan('a1', A, 31 * DAY)]
    saveProfiles(B)
    setToken(TOK_B)

    await syncOfflineScans()

    expect(wire).toEqual([])
    expect(archived()).toEqual(['a1:expired'])
    expect(spies.reportFailure).not.toHaveBeenCalled()
    expect(spies.addReject).not.toHaveBeenCalled()
  })
})

describe('6–7. the line drops and comes back; nothing goes twice', () => {
  it('each scan reaches the server once, as its owner, with the id it was made with', async () => {
    store.queue = [scan('a1', A), scan('b1', B)]
    saveProfiles(A, B)
    setToken(TOK_A)

    server = () => 'drop'
    await syncOfflineScans()
    expect(wire).toEqual([])
    expect(queued()).toEqual(['a1', 'b1'])

    server = () => ({ status: 200, data: { action: 'CheckIn' } })
    await syncOfflineScans()
    await syncOfflineScans()

    expect(wire.map((w) => `${w.clientScanId}:${w.as}`)).toEqual(['a1:emp-a', 'b1:emp-b'])
    expect(queued()).toEqual([])
  })

  it('two drains asked for at once are one drain: no scan is sent twice', async () => {
    store.queue = [scan('a1', A), scan('b1', B)]
    saveProfiles(A, B)
    setToken(TOK_B)

    await Promise.all([syncOfflineScans(), syncOfflineScans(), syncOfflineScans()])

    expect(wire.map((w) => w.clientScanId).sort()).toEqual(['a1', 'b1'])
  })

  it('a concurrent drain rechecks A’s profile before sending A’s exit selfie after B’s scan', async () => {
    const exit = { ...scan('a-exit', A), photoBase64: 'synthetic-selfie' }
    store.queue = [exit, scan('b1', B)]
    saveProfiles(A, B)
    setToken(TOK_B)
    server = ({ clientScanId }) => {
      if (clientScanId === 'b1') saveProfiles(B)
      return { status: 200, data: { action: 'CheckIn' } }
    }

    await Promise.all([syncOfflineScans(), syncOfflineScans()])
    expect(wire).toEqual([{ clientScanId: 'b1', as: B, status: 200 }])
    expect(store.queue).toEqual([exit])
    expect(spies.rememberCheckOut).not.toHaveBeenCalled()

    saveProfiles(A, B)
    await syncOfflineScans()
    expect(wire.slice(1)).toEqual([{ clientScanId: 'a-exit', as: A, status: 200 }])
    expect(archived()).toEqual(['b1:sent', 'a-exit:sent'])
    expect(getToken()).toBe(TOK_B)
  })
})

describe('a legacy scan with no owner stamp (queued by a build from before the stamp)', () => {
  it('is held: never sent as whoever is signed in, never deleted', async () => {
    store.queue = [scan('old', undefined)]
    saveProfiles(A, B)
    setToken(TOK_A)

    await syncOfflineScans()

    expect(wire).toEqual([])
    expect(queued()).toEqual(['old'])
    expect(spies.reportFailure).not.toHaveBeenCalled()
  })

  it('past thirty days it is archived as expired, with no report and no banner for anybody', async () => {
    store.queue = [scan('old', undefined, 31 * DAY)]
    setToken(TOK_A)

    await syncOfflineScans()

    expect(wire).toEqual([])
    expect(archived()).toEqual(['old:expired'])
    expect(spies.reportFailure).not.toHaveBeenCalled()
    expect(spies.addReject).not.toHaveBeenCalled()
  })
})

describe('an old scan the archive cannot take', () => {
  it('stays in the queue, and does not stop the pass: the signed-in person’s scans still go', async () => {
    store.queue = [scan('old', undefined, 31 * DAY), scan('b1', B)]
    store.archiveFull = new Set(['old'])
    saveProfiles(B)
    setToken(TOK_B)

    await syncOfflineScans()

    expect(wire).toEqual([{ clientScanId: 'b1', as: B, status: 200 }])
    expect(queued()).toEqual(['old'])
    expect(archived()).toEqual(['b1:sent'])
  })
})
