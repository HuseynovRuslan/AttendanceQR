import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * Failure reports («Problemlər» rows) on a phone with two accounts, A and B — through the real api/client and the real
 * report call, so what is checked is the token on the wire. A report belongs to the person whose scan failed, fixed
 * when it is raised; it never goes out in the name of whoever is signed in when it is finally sent.
 */

// The platform tags every report carries — a stand-in, so the test does not depend on the runtime's navigator.
vi.mock('./geo', () => ({ platform: () => 'android', permissionState: async () => 'granted' }))

import { getToken, setToken, setUnauthorizedHandler } from '../api/client'
import { decodeJwt } from './jwt'
import { flushFailures, reportFailure } from './scanFailures'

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
const KEY = 'attendanceqr.pendingFailures'

function saveProfiles(...owners: string[]) {
  localStorage.setItem('attendanceqr.profiles', JSON.stringify(owners.map((o, i) => ({ employeeId: o, name: o, token: jwt(o), addedAtMs: i }))))
}

/** Every report that reached the network: whose token it carried, and which reason. */
let wire: { as: string | null; reason: string }[] = []
let online = true
/** Runs while a report is on the wire — to raise another report in the middle of a flush. */
let during: (() => void) | null = null
/** The status the server answers with — 202 Accepted unless a test says otherwise. */
let answer = 202

const kept = () => JSON.parse(localStorage.getItem(KEY) ?? '[]') as { reason: string; employeeId?: string }[]
/** Fire-and-forget work (the tags, the request, the keep) settles over a few turns. */
const settle = async () => { for (let i = 0; i < 20; i++) await new Promise((r) => setTimeout(r, 0)) }

beforeEach(() => {
  vi.stubGlobal('localStorage', memoryStorage())
  vi.stubGlobal('sessionStorage', memoryStorage())
  vi.stubGlobal('window', { location: { pathname: '/', set href(_v: string) { /* not followed */ } } })
  wire = []
  online = true
  during = null
  answer = 202
  vi.stubGlobal('fetch', vi.fn(async (_url: string, init: { headers: Record<string, string>; body: string }) => {
    if (!online) throw new TypeError('Failed to fetch')
    const token = init.headers.Authorization?.replace('Bearer ', '') ?? null
    wire.push({ as: token ? decodeJwt(token)?.sub ?? null : null, reason: (JSON.parse(init.body) as { reason: string }).reason })
    during?.()
    return { status: answer, text: async () => '' }
  }))
})
afterEach(() => {
  setUnauthorizedHandler(() => {})
  vi.unstubAllGlobals()
})

describe('a report is stamped with its owner when it is raised', () => {
  it('raised for A, sent after the switch to B: it goes with A’s token', async () => {
    saveProfiles(A, B)
    setToken(jwt(A))
    reportFailure('GpsDenied')
    setToken(jwt(B)) // the switch, while the report's tags are still being gathered

    await settle()

    expect(wire).toEqual([{ as: A, reason: 'GpsDenied' }])
    expect(kept()).toEqual([])
  })

  it('the caller’s own owner wins over whoever is signed in (the drain reports as the scan’s owner)', async () => {
    saveProfiles(A, B)
    setToken(jwt(B))
    reportFailure('OfflineRejected', undefined, '2026-12-16T08:00:00Z', A)

    await settle()

    expect(wire).toEqual([{ as: A, reason: 'OfflineRejected' }])
  })

  it('A gone from the phone by the time it leaves: nothing is sent, and the report is kept under A', async () => {
    saveProfiles(B)
    setToken(jwt(A))
    reportFailure('NetworkError')
    setToken(jwt(B))

    await settle()

    expect(wire).toEqual([])
    expect(kept()).toEqual([expect.objectContaining({ reason: 'NetworkError', employeeId: A })])
  })

  it('raised with nobody signed in: held, never sent', async () => {
    reportFailure('CameraDenied')
    await settle()

    expect(wire).toEqual([])
    expect(kept()).toEqual([expect.objectContaining({ reason: 'CameraDenied' })])
    expect(kept()[0].employeeId).toBeUndefined()
  })
})

describe('flushing the kept reports', () => {
  it('each goes as its own owner; one whose owner is not on the phone is kept, not dropped; an unstamped one is held', async () => {
    localStorage.setItem(KEY, JSON.stringify([
      { reason: 'r-a', employeeId: A },
      { reason: 'r-legacy' }, // kept by an older build, which left the active session's reports unstamped
      { reason: 'r-b', employeeId: B },
    ]))
    saveProfiles(B)
    setToken(jwt(B))

    await flushFailures()

    expect(wire).toEqual([{ as: B, reason: 'r-b' }])
    expect(kept().map((p) => p.reason)).toEqual(['r-a', 'r-legacy'])

    // A is added back to the phone: A's report goes, with A's token. The unstamped one still never goes.
    saveProfiles(A, B)
    await flushFailures()

    expect(wire).toEqual([{ as: B, reason: 'r-b' }, { as: A, reason: 'r-a' }])
    expect(kept().map((p) => p.reason)).toEqual(['r-legacy'])
  })

  it('offline: everything is kept for the next try', async () => {
    localStorage.setItem(KEY, JSON.stringify([{ reason: 'r-a', employeeId: A }]))
    setToken(jwt(A))
    online = false

    await flushFailures()

    expect(kept().map((p) => p.reason)).toEqual(['r-a'])
  })

  it('two flushes at once are one: no report is sent twice', async () => {
    localStorage.setItem(KEY, JSON.stringify([{ reason: 'r-a', employeeId: A }, { reason: 'r-a2', employeeId: A }]))
    setToken(jwt(A))

    await Promise.all([flushFailures(), flushFailures()])

    expect(wire.map((w) => w.reason)).toEqual(['r-a', 'r-a2'])
    expect(kept()).toEqual([])
  })

  it('a report raised while a flush is on its way is not lost', async () => {
    localStorage.setItem(KEY, JSON.stringify([{ reason: 'r-a', employeeId: A }]))
    setToken(jwt(A))
    // While r-a is on the wire, the person signs out and a new report is raised with nobody to send it as: it is written
    // into the kept list at once — and the flush, finishing after, must not overwrite it with its own older list.
    during = () => {
      during = null
      localStorage.removeItem('attendanceqr.jwt')
      reportFailure('CameraDenied')
    }

    await flushFailures()
    await settle()

    expect(wire.map((w) => w.reason)).toEqual(['r-a'])
    expect(kept().map((p) => p.reason)).toEqual(['CameraDenied'])
  })
})

describe('a late 401 for A’s report does not end B’s session', () => {
  it('raised as A, the phone switches to B while it is on the wire, the server refuses A’s token: B stays signed in, the report is kept under A', async () => {
    saveProfiles(A, B)
    const profilesBefore = localStorage.getItem('attendanceqr.profiles')
    const told: [string | null, boolean][] = []
    setUnauthorizedHandler((dead, ended) => told.push([dead, ended]))
    setToken(jwt(A))
    answer = 401
    during = () => {
      during = null
      setToken(jwt(B)) // the switch, while A's report is waiting for its answer
    }

    reportFailure('GpsDenied')
    await settle()

    expect(wire).toEqual([{ as: A, reason: 'GpsDenied' }])
    expect(getToken()).toBe(jwt(B))
    expect(told).toEqual([[jwt(A), false]])
    expect(localStorage.getItem('attendanceqr.profiles')).toBe(profilesBefore)
    expect(kept()).toEqual([expect.objectContaining({ reason: 'GpsDenied', employeeId: A })])
  })

  it('flushed with B signed in, sent with A’s saved token, refused: B stays signed in, the report is kept under A', async () => {
    localStorage.setItem(KEY, JSON.stringify([{ reason: 'r-a', employeeId: A }]))
    saveProfiles(A, B)
    const told: [string | null, boolean][] = []
    setUnauthorizedHandler((dead, ended) => told.push([dead, ended]))
    setToken(jwt(B))
    answer = 401

    await flushFailures()

    expect(wire).toEqual([{ as: A, reason: 'r-a' }])
    expect(getToken()).toBe(jwt(B))
    expect(told).toEqual([[jwt(A), false]])
    expect(kept()).toEqual([{ reason: 'r-a', employeeId: A }])
  })
})
