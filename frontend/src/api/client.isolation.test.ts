import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  activeEmployeeId,
  apiRequest,
  getToken,
  isOwnerUnavailable,
  OwnerUnavailableError,
  setToken,
  setUnauthorizedHandler,
  tokenForOwner,
} from './client'

/**
 * Two accounts on one phone (a crew phone): every request that carries somebody's record goes out with THAT person's
 * token, chosen at the moment it leaves (`asOwner`), and a 401 ends a session only when the token refused is still the
 * active one. Synthetic people and tokens; fetch and storage are stand-ins, nothing leaves the machine.
 */

/** A Storage good enough for these tests — the browser's is not there under node. */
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

function jwt(sub: string, version = '1'): string {
  const b64 = (o: object) => btoa(JSON.stringify(o)).replace(/=+$/, '').replace(/\+/g, '-').replace(/\//g, '_')
  return `${b64({ alg: 'HS256' })}.${b64({ sub, tv: version, role: 'Employee' })}.sig`
}

const A = 'emp-a'
const B = 'emp-b'
const TOK_A = jwt(A)
const TOK_B = jwt(B)

function saveProfiles(rows: { employeeId: string; token: string }[]) {
  localStorage.setItem('attendanceqr.profiles', JSON.stringify(rows.map((r) => ({ ...r, name: r.employeeId, addedAtMs: 1 }))))
}

/** The Authorization header of every request that reached the network, in order. */
let sent: (string | undefined)[] = []
/** What the server answers with; `during` runs while the request is "on the wire" (before the answer). */
let answer: { status: number; during?: () => void } = { status: 200 }
let handlerCalls: { dead: string | null; ended: boolean }[] = []

beforeEach(() => {
  vi.stubGlobal('localStorage', memoryStorage())
  vi.stubGlobal('sessionStorage', memoryStorage())
  vi.stubGlobal('window', { location: { pathname: '/', set href(_v: string) { /* not followed */ } } })
  sent = []
  answer = { status: 200 }
  handlerCalls = []
  setUnauthorizedHandler((dead, ended) => { handlerCalls.push({ dead, ended }) })
  vi.stubGlobal('fetch', vi.fn(async (_url: string, init: { headers: Record<string, string> }) => {
    sent.push(init.headers.Authorization)
    answer.during?.()
    return { status: answer.status, text: async () => JSON.stringify({ ok: answer.status < 400 }) }
  }))
})
afterEach(() => vi.unstubAllGlobals())

describe('asOwner — the token is the owner’s, never whoever is signed in', () => {
  it('uses the active session when it is the owner’s', async () => {
    setToken(TOK_A)
    await apiRequest('/api/attendance/scan', { method: 'POST', asOwner: A })
    expect(sent).toEqual([`Bearer ${TOK_A}`])
    expect(tokenForOwner(A)).toEqual({ token: TOK_A, active: true })
  })

  it('a personal phone with no saved profiles still sends as its only account', async () => {
    setToken(TOK_A)
    expect(localStorage.getItem('attendanceqr.profiles')).toBeNull()
    await apiRequest('/api/attendance/scan', { method: 'POST', asOwner: A })
    expect(sent).toEqual([`Bearer ${TOK_A}`])
  })

  it('after a switch to B, A’s record goes with A’s saved token — not B’s', async () => {
    saveProfiles([{ employeeId: A, token: TOK_A }, { employeeId: B, token: TOK_B }])
    setToken(TOK_B)
    await apiRequest('/api/attendance/scan', { method: 'POST', asOwner: A })
    expect(sent).toEqual([`Bearer ${TOK_A}`])
    expect(tokenForOwner(A)).toEqual({ token: TOK_A, active: false })
  })

  it('an owner this phone holds no token for: nothing is sent, and the caller is told why with a throw', async () => {
    setToken(TOK_B)
    saveProfiles([{ employeeId: B, token: TOK_B }])
    const err = await apiRequest('/api/attendance/scan', { method: 'POST', asOwner: A }).catch((e: unknown) => e)
    expect(err).toBeInstanceOf(OwnerUnavailableError)
    expect(isOwnerUnavailable(err)).toBe(true)
    expect((err as OwnerUnavailableError).owner).toBe(A)
    expect(sent).toEqual([])
  })

  it('nobody signed in and no profiles: still nothing sent', async () => {
    const err = await apiRequest('/api/attendance/scan', { method: 'POST', asOwner: A }).catch((e: unknown) => e)
    expect(isOwnerUnavailable(err)).toBe(true)
    expect(sent).toEqual([])
  })

  it('a corrupted saved row (A’s id, somebody else’s token) is not trusted to speak for A', async () => {
    setToken(TOK_B)
    saveProfiles([{ employeeId: A, token: jwt('emp-c') }])
    const err = await apiRequest('/api/attendance/scan', { method: 'POST', asOwner: A }).catch((e: unknown) => e)
    expect(isOwnerUnavailable(err)).toBe(true)
    expect(sent).toEqual([])
  })

  it('a plain network failure is not mistaken for «no owner»', async () => {
    setToken(TOK_A)
    vi.stubGlobal('fetch', vi.fn(async () => { throw new TypeError('Failed to fetch') }))
    const err = await apiRequest('/x', { asOwner: A }).catch((e: unknown) => e)
    expect(isOwnerUnavailable(err)).toBe(false)
  })

  it('activeEmployeeId reads the session as it is now', () => {
    expect(activeEmployeeId()).toBeNull()
    setToken(TOK_A)
    expect(activeEmployeeId()).toBe(A)
    setToken(TOK_B)
    expect(activeEmployeeId()).toBe(B)
  })
})

describe('a 401 ends a session only when the refused token is still the active one', () => {
  it('the active session’s own 401 ends it, as before — and says which token died', async () => {
    setToken(TOK_A)
    answer = { status: 401 }
    await apiRequest('/api/attendance/me')
    expect(getToken()).toBeNull()
    expect(handlerCalls).toEqual([{ dead: TOK_A, ended: true }])
  })

  it('asOwner of the active account: its 401 ends that session too', async () => {
    setToken(TOK_A)
    answer = { status: 401 }
    await apiRequest('/api/attendance/scan', { method: 'POST', asOwner: A })
    expect(getToken()).toBeNull()
    expect(handlerCalls).toEqual([{ dead: TOK_A, ended: true }])
  })

  it('A’s late 401, answered after the phone switched to B: B stays signed in', async () => {
    saveProfiles([{ employeeId: A, token: TOK_A }, { employeeId: B, token: TOK_B }])
    setToken(TOK_A)
    // The switch happens while A's request is on the wire.
    answer = { status: 401, during: () => setToken(TOK_B) }
    await apiRequest('/api/attendance/me')
    expect(sent).toEqual([`Bearer ${TOK_A}`])
    expect(getToken()).toBe(TOK_B)
    expect(handlerCalls).toEqual([{ dead: TOK_A, ended: false }])
  })

  it('a saved profile’s 401 (sent asOwner while B is active) never touches B’s session', async () => {
    saveProfiles([{ employeeId: A, token: TOK_A }, { employeeId: B, token: TOK_B }])
    setToken(TOK_B)
    answer = { status: 401 }
    await apiRequest('/api/attendance/scan', { method: 'POST', asOwner: A })
    expect(sent).toEqual([`Bearer ${TOK_A}`])
    expect(getToken()).toBe(TOK_B)
    expect(handlerCalls).toEqual([{ dead: TOK_A, ended: false }])
  })

  it('an explicit token (the account switcher checking a profile) never calls the handler', async () => {
    setToken(TOK_B)
    answer = { status: 401 }
    await apiRequest('/api/employees/me', { token: TOK_A })
    expect(sent).toEqual([`Bearer ${TOK_A}`])
    expect(getToken()).toBe(TOK_B)
    expect(handlerCalls).toEqual([])
  })

  it('a 401 on a request without auth (login) changes nothing', async () => {
    setToken(TOK_B)
    answer = { status: 401 }
    await apiRequest('/api/auth/login', { method: 'POST', auth: false })
    expect(sent).toEqual([undefined])
    expect(getToken()).toBe(TOK_B)
    expect(handlerCalls).toEqual([])
  })

  it('a saved profile’s refusal never ends a support session either', async () => {
    // The impersonation exit runs only for a request that went with the active session's token.
    localStorage.setItem('attendanceqr.jwt', TOK_B)
    localStorage.setItem('attendanceqr.jwt.super', 'operator-token')
    localStorage.setItem('attendanceqr.impersonation', JSON.stringify({ tenantName: 'T', adminName: 'O' }))
    saveProfiles([{ employeeId: A, token: TOK_A }])
    vi.stubGlobal('fetch', vi.fn(async () => ({ status: 400, text: async () => JSON.stringify({ error: 'TenantUnresolved' }) })))
    await apiRequest('/api/attendance/scan', { method: 'POST', asOwner: A })
    expect(localStorage.getItem('attendanceqr.jwt')).toBe(TOK_B)
    expect(localStorage.getItem('attendanceqr.jwt.super')).toBe('operator-token')
  })

  it('control — the support session’s own refusal still ends it: the operator’s token comes back', async () => {
    localStorage.setItem('attendanceqr.jwt', 'support-1')
    localStorage.setItem('attendanceqr.jwt.super', 'operator-token')
    localStorage.setItem('attendanceqr.impersonation', JSON.stringify({ tenantName: 'T', adminName: 'O' }))
    vi.stubGlobal('fetch', vi.fn(async () => ({ status: 400, text: async () => JSON.stringify({ error: 'TenantUnresolved' }) })))
    await apiRequest('/api/attendance/me')
    expect(localStorage.getItem('attendanceqr.jwt')).toBe('operator-token')
    expect(localStorage.getItem('attendanceqr.impersonation')).toBeNull()
  })

  it('a late refusal of a support session the operator has already left does not end the next one', async () => {
    localStorage.setItem('attendanceqr.jwt', 'support-1')
    localStorage.setItem('attendanceqr.jwt.super', 'operator-token')
    localStorage.setItem('attendanceqr.impersonation', JSON.stringify({ tenantName: 'T', adminName: 'O' }))
    vi.stubGlobal('fetch', vi.fn(async () => {
      // While session 1's request is on its way, the operator has left it and started session 2.
      localStorage.setItem('attendanceqr.jwt', 'support-2')
      localStorage.setItem('attendanceqr.impersonation', JSON.stringify({ tenantName: 'T2', adminName: 'O' }))
      return { status: 400, text: async () => JSON.stringify({ error: 'TenantUnresolved' }) }
    }))
    await apiRequest('/api/attendance/me')
    expect(localStorage.getItem('attendanceqr.jwt')).toBe('support-2')
    expect(localStorage.getItem('attendanceqr.impersonation')).toContain('T2')
  })
})
