import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { SiteVisitBody } from '../api/siteVisits'
import type { QueuedVisit } from './siteVisitQueue'

/**
 * The site-visit queue's rules, without a browser: what each answer means for a visit waiting on the phone, how long it
 * waits before the next try, and whose account it is ever sent as.
 *
 * The one failure this exists to prevent twice over: a refusal retried for ever (a queue that resent a 403 every
 * minute was a storm of thousands of requests once), and a visit sent in somebody else's name on a shared phone.
 */

const net = vi.hoisted(() => ({ record: vi.fn(), token: 'tok-me' as string | null, profiles: [] as { employeeId: string; token: string }[] }))
const store = vi.hoisted(() => ({ items: new Map<string, unknown>() }))

// The queue sends each visit asOwner (lib/siteVisits.sendVisitAs). The real apiRequest picks the owner's token as the
// request leaves — the active session's when it is theirs, else their saved profile's — and throws, having sent
// nothing, when the phone holds neither (api/client; on the wire in siteVisits.isolation.test.ts). The same rule here,
// over this file's fake session and profiles; net.record sees the body and the token it went with.
vi.mock('../api/client', () => ({
  getToken: () => net.token,
  apiRequest: async (_path: string, opts: { body: unknown; asOwner?: string }) => {
    const active = net.token === 'tok-me' ? 'me' : null
    const token = opts.asOwner === active ? net.token : net.profiles.find((p) => p.employeeId === opts.asOwner)?.token
    if (!token) throw Object.assign(new Error('No token for the owner'), { ownerUnavailable: true })
    return net.record(opts.body, { token })
  },
  isOwnerUnavailable: (e: unknown) => (e as { ownerUnavailable?: unknown } | null)?.ownerUnavailable === true,
}))
vi.mock('../api/siteVisits', () => ({ RECORD_TIMEOUT_MS: 30_000 }))
vi.mock('./jwt', () => ({ decodeJwt: (t: string) => ({ sub: t === 'tok-me' ? 'me' : 'other' }) }))
vi.mock('./profiles', () => ({ listProfiles: () => net.profiles }))
vi.mock('./siteVisitQueue', () => ({
  allVisits: async () => [...store.items.values()],
  saveVisit: async (v: QueuedVisit) => { store.items.set(v.body.clientVisitId, structuredClone(v)) },
  dropVisit: async (id: string) => { store.items.delete(id) },
}))

const { ABANDONED_AFTER_MS, classifyAnswer, isRetake, queued, refusalText, retryDelayMs, syncSiteVisits } = await import('./siteVisits')

function body(id: string): SiteVisitBody {
  return {
    clientVisitId: id, latitude: 40.41, longitude: 49.87, accuracyMeters: 12, capturedAtUtc: '2026-12-07T06:00:00.000Z',
    offline: false, mockLocation: false, note: null, photoBase64: 'data:image/jpeg;base64,AAAA',
  }
}

function put(v: QueuedVisit) {
  store.items.set(v.body.clientVisitId, v)
}

const item = (id: string) => store.items.get(id) as QueuedVisit | undefined

beforeEach(() => {
  store.items.clear()
  net.token = 'tok-me'
  net.profiles = []
  net.record.mockReset()
})

afterEach(() => vi.useRealTimers())

describe('what an answer means for a waiting visit', () => {
  it('the server has it — also when it already had it from an earlier send', () => {
    expect(classifyAnswer(201, {})).toBe('sent')
    expect(classifyAnswer(200, {})).toBe('sent')
  })

  it('a refusal is final, never retried', () => {
    for (const status of [400, 403, 404, 409, 413, 422]) expect(classifyAnswer(status, { error: 'X' })).toBe('refused')
  })

  it('the line, the server or a switched-off module: later', () => {
    for (const status of [408, 429, 500, 502, 503, 504]) expect(classifyAnswer(status, null)).toBe('retry')
    expect(classifyAnswer(403, { error: 'FeatureDisabled' })).toBe('retry')
  })

  it('an ended session waits for that person to sign in', () => {
    expect(classifyAnswer(401, null)).toBe('wait')
  })

  it('tries again less and less often, and never stops', () => {
    expect([1, 2, 3, 4, 5, 50].map(retryDelayMs)).toEqual([60_000, 300_000, 900_000, 3_600_000, 3_600_000, 3_600_000])
  })
})

describe('what the person is told', () => {
  it('a face that did not pass is a retake, a fake GPS is not', () => {
    expect(isRetake('FaceMismatch')).toBe(true)
    expect(isRetake('NoFace')).toBe(true)
    expect(isRetake('MultiFace')).toBe(true)
    expect(isRetake('MockLocation')).toBe(false)
    expect(refusalText('MockLocation')).toMatch(/saxta GPS/)
    expect(refusalText('SomethingNew')).toBe('Ziyarət qeyd olunmadı. Yenidən cəhd edin.')
  })

  it('a visit that could not be sent now goes on the phone marked as made offline', () => {
    const q = queued('me', body('v1'), 1000)
    expect(q.body.offline).toBe(true)
    expect(q.nextAttemptAtMs).toBe(1000)
    expect(q.attempts).toBe(0)
  })
})

describe('sending what waits', () => {
  it('a visit the server takes leaves the phone; it is sent as made offline', async () => {
    put(queued('me', body('v1')))
    net.record.mockResolvedValue({ status: 201, data: { id: 's1' } })
    await syncSiteVisits()
    expect(net.record).toHaveBeenCalledTimes(1)
    expect(net.record.mock.calls[0][0]).toMatchObject({ clientVisitId: 'v1', offline: true })
    expect(net.record.mock.calls[0][1]).toEqual({ token: 'tok-me' })   // the signed-in account's own session
    expect(item('v1')).toBeUndefined()
  })

  it('a refused visit stays on the phone, marked, and is never sent again', async () => {
    put(queued('me', body('v1')))
    net.record.mockResolvedValue({ status: 422, data: { error: 'MockLocation' } })
    await syncSiteVisits()
    expect(item('v1')?.refused?.code).toBe('MockLocation')
    await syncSiteVisits()
    expect(net.record).toHaveBeenCalledTimes(1)
  })

  it('no answer: kept, tried later, and the rest wait for the line instead of each timing out', async () => {
    put({ ...queued('me', body('v1')), queuedAtMs: 1 })
    put({ ...queued('me', body('v2')), queuedAtMs: 2 })
    net.record.mockRejectedValue(new TypeError('Failed to fetch'))
    const before = Date.now()
    await syncSiteVisits()
    expect(net.record).toHaveBeenCalledTimes(1)
    expect(item('v1')?.attempts).toBe(1)
    expect(item('v1')!.nextAttemptAtMs).toBeGreaterThanOrEqual(before + 60_000)
    expect(item('v2')?.attempts).toBe(0)
  })

  it('a server error is retried later without holding the others', async () => {
    put({ ...queued('me', body('v1')), queuedAtMs: 1 })
    put({ ...queued('me', body('v2')), queuedAtMs: 2 })
    net.record.mockResolvedValueOnce({ status: 503, data: null }).mockResolvedValueOnce({ status: 201, data: {} })
    await syncSiteVisits()
    expect(item('v1')?.attempts).toBe(1)
    expect(item('v2')).toBeUndefined()
  })

  it('not before its time', async () => {
    put({ ...queued('me', body('v1')), nextAttemptAtMs: Date.now() + 60_000 })
    await syncSiteVisits()
    expect(net.record).not.toHaveBeenCalled()
  })

  it('another account’s visit goes only as that account — and waits when it is not on this phone', async () => {
    put(queued('colleague', body('v1')))
    await syncSiteVisits()
    expect(net.record).not.toHaveBeenCalled()
    expect(item('v1')).toBeDefined()

    net.profiles = [{ employeeId: 'colleague', token: 'tok-colleague' }]
    net.record.mockResolvedValue({ status: 201, data: {} })
    await syncSiteVisits()
    expect(net.record.mock.calls[0][1]).toEqual({ token: 'tok-colleague' })
    expect(item('v1')).toBeUndefined()
  })

  it('signed out: nothing is sent', async () => {
    net.token = null
    put(queued('me', body('v1')))
    await syncSiteVisits()
    expect(net.record).not.toHaveBeenCalled()
  })

  it('a visit nobody on this phone can send goes after thirty days — never one whose account is still here', async () => {
    // A shared crew phone: «gone» signed out and was removed from it. Their selfie is not kept for good; a colleague
    // still saved here, and the person signed in, keep theirs however old — they see it, and it is sent.
    const now = Date.now()
    const old = now - ABANDONED_AFTER_MS - 60_000
    const later = now + 60 * 60_000
    put({ ...queued('gone', body('gone-old')), queuedAtMs: old, nextAttemptAtMs: later })
    put({ ...queued('gone', body('gone-recent')), queuedAtMs: now - 60_000, nextAttemptAtMs: later })
    put({ ...queued('colleague', body('saved-old')), queuedAtMs: old, nextAttemptAtMs: later })
    put({ ...queued('me', body('mine-old')), queuedAtMs: old, refused: { code: 'MockLocation', atMs: old } })
    net.profiles = [{ employeeId: 'colleague', token: 'tok-colleague' }]

    await syncSiteVisits()

    expect(item('gone-old')).toBeUndefined()
    expect(item('gone-recent')).toBeDefined()
    expect(item('saved-old')).toBeDefined()
    expect(item('mine-old')?.refused?.code).toBe('MockLocation')
    expect(net.record).not.toHaveBeenCalled()
  })

  it('with nobody signed in nothing is dropped — the next person to sign in may be the one it belongs to', async () => {
    net.token = null
    put({ ...queued('gone', body('v1')), queuedAtMs: Date.now() - ABANDONED_AFTER_MS - 60_000 })
    await syncSiteVisits()
    expect(item('v1')).toBeDefined()
  })
})
