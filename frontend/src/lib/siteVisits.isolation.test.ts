import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * Queued «Sahə ziyarəti» visits on a phone with two accounts, A and B — through the real api/client, so what is checked
 * is the token on the wire. A visit goes only as the person who made it, with their token chosen as it leaves.
 * Only the queue's storage (IndexedDB) is a stand-in. Synthetic people and tokens.
 */

interface Visit {
  employeeId: string
  body: { clientVisitId: string; [k: string]: unknown }
  queuedAtMs: number
  attempts: number
  nextAttemptAtMs: number
  refused?: { code: string; atMs: number }
}
const store = vi.hoisted(() => ({ visits: [] as Visit[] }))

vi.mock('./siteVisitQueue', () => ({
  allVisits: async () => store.visits.map((v) => ({ ...v })),
  saveVisit: async (v: Visit) => {
    store.visits = store.visits.map((x) => (x.body.clientVisitId === v.body.clientVisitId ? { ...v } : x))
  },
  dropVisit: async (id: string) => {
    store.visits = store.visits.filter((x) => x.body.clientVisitId !== id)
  },
}))

import { getToken, setToken, setUnauthorizedHandler } from '../api/client'
import { decodeJwt } from './jwt'
import { listProfiles } from './profiles'
import { syncSiteVisits } from './siteVisits'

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

function saveProfiles(...owners: string[]) {
  localStorage.setItem('attendanceqr.profiles', JSON.stringify(owners.map((o, i) => ({ employeeId: o, name: o, token: jwt(o), addedAtMs: i }))))
}

function visit(id: string, employeeId: string): Visit {
  const now = Date.now()
  return {
    employeeId,
    body: { clientVisitId: id, latitude: 40.4, longitude: 49.8, accuracyMeters: 12, capturedAtUtc: new Date(now).toISOString(), offline: true, mockLocation: null, note: null, photoBase64: 'x' },
    queuedAtMs: now, attempts: 0, nextAttemptAtMs: now,
  }
}

let wire: { id: string; as: string | null }[] = []
let sessionsEnded = 0
let server: (req: { id: string; token: string | null }) => number = () => 201

beforeEach(() => {
  vi.stubGlobal('localStorage', memoryStorage())
  vi.stubGlobal('sessionStorage', memoryStorage())
  vi.stubGlobal('window', { location: { pathname: '/', set href(_v: string) { /* not followed */ } } })
  store.visits = []
  wire = []
  server = () => 201
  // AuthContext's handler: it changes nothing unless the active session ended, and never edits the saved list. Here
  // it only counts the sessions ended, which must stay at zero while B is the one signed in.
  sessionsEnded = 0
  setUnauthorizedHandler((_dead, sessionEnded) => {
    if (sessionEnded) sessionsEnded++
  })
  vi.stubGlobal('fetch', vi.fn(async (_url: string, init: { headers: Record<string, string>; body: string }) => {
    const token = init.headers.Authorization?.replace('Bearer ', '') ?? null
    const id = (JSON.parse(init.body) as { clientVisitId: string }).clientVisitId
    wire.push({ id, as: token ? decodeJwt(token)?.sub ?? null : null })
    const status = server({ id, token })
    return { status, text: async () => JSON.stringify(status < 400 ? { id } : {}) }
  }))
})
afterEach(() => vi.unstubAllGlobals())

const left = () => store.visits.map((v) => v.body.clientVisitId)

describe('a visit goes only as the person who made it', () => {
  it('A’s visit, with B signed in: sent with A’s saved token', async () => {
    store.visits = [visit('v-a', A)]
    saveProfiles(A, B)
    setToken(jwt(B))

    await syncSiteVisits()

    expect(wire).toEqual([{ id: 'v-a', as: A }])
    expect(left()).toEqual([])
  })

  it('A and B both waiting: each with its own token', async () => {
    store.visits = [visit('v-a', A), visit('v-b', B)]
    saveProfiles(A, B)
    setToken(jwt(B))

    await syncSiteVisits()

    expect(wire).toEqual([{ id: 'v-a', as: A }, { id: 'v-b', as: B }])
  })

  it('overlapping drains: removing A mid-pass holds A’s next visit and still sends B’s once', async () => {
    store.visits = [visit('a1', A), visit('a2', A), visit('b1', B)]
    saveProfiles(A, B)
    setToken(jwt(A))
    server = ({ id }) => {
      if (id === 'a1') {
        setToken(jwt(B))
        saveProfiles(B)
        return 401
      }
      return 201
    }

    await Promise.all([syncSiteVisits(), syncSiteVisits()])

    expect(wire).toEqual([{ id: 'a1', as: A }, { id: 'b1', as: B }])
    expect(left()).toEqual(['a1', 'a2'])
    expect(store.visits.map(v => [v.employeeId, v.attempts])).toEqual([[A, 0], [A, 0]])
    expect(getToken()).toBe(jwt(B))
    expect(sessionsEnded).toBe(0)

    saveProfiles(A, B)
    server = () => 201
    await syncSiteVisits()
    expect(wire.slice(2)).toEqual([{ id: 'a1', as: A }, { id: 'a2', as: A }])
    expect(left()).toEqual([])
  })

  it('a switch to B in the middle of the pass: A’s next visit still goes as A', async () => {
    store.visits = [visit('v-a1', A), visit('v-a2', A)]
    saveProfiles(A, B)
    setToken(jwt(A))
    server = ({ id }) => {
      if (id === 'v-a1') setToken(jwt(B))
      return 201
    }

    await syncSiteVisits()

    expect(wire).toEqual([{ id: 'v-a1', as: A }, { id: 'v-a2', as: A }])
  })

  it('no token for A on the phone: A’s visit is not sent, not dropped, and no attempt is counted', async () => {
    store.visits = [visit('v-a', A), visit('v-b', B)]
    saveProfiles(B)
    setToken(jwt(B))

    await syncSiteVisits()

    expect(wire).toEqual([{ id: 'v-b', as: B }])
    expect(store.visits).toEqual([expect.objectContaining({ employeeId: A, attempts: 0 })])
  })

  it('A’s token refused (401) while B is signed in: A’s visit waits, B stays signed in, nothing is sent as B', async () => {
    store.visits = [visit('v-a', A), visit('v-b', B)]
    saveProfiles(A, B)
    setToken(jwt(B))
    server = ({ token }) => (token === jwt(A) ? 401 : 201)

    await syncSiteVisits()

    expect(getToken()).toBe(jwt(B))
    expect(sessionsEnded).toBe(0)
    expect(left()).toEqual(['v-a'])
    // The saved list is left as it is: a 401 the person holding the phone did not see removes nothing.
    expect(listProfiles().map((p) => p.employeeId)).toEqual([A, B])
    // A's visit only ever went as A.
    expect(wire.filter((w) => w.id === 'v-a').map((w) => w.as)).toEqual([A])

    // The next pass: still never as B, and still kept.
    await syncSiteVisits()
    expect(wire.filter((w) => w.id === 'v-a' && w.as !== A)).toEqual([])
    expect(left()).toEqual(['v-a'])
  })

  it('a visit row with no owner (old or damaged) is never sent as the person signed in now; it waits', async () => {
    const orphan = visit('v-none', A)
    // An old row: the owner field missing altogether.
    delete (orphan as Partial<Visit>).employeeId
    store.visits = [orphan as Visit, visit('v-b', B)]
    saveProfiles(B)
    setToken(jwt(B))

    await syncSiteVisits()

    expect(wire).toEqual([{ id: 'v-b', as: B }])
    expect(left()).toEqual(['v-none'])
    expect(store.visits[0].attempts).toBe(0)
  })
})
