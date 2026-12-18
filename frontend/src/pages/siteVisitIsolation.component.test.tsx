// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { setToken } from '../api/client'
import { holdReloads, reloadsHeld } from '../lib/chunkLoad'
import { finishSwitch } from '../lib/switchReload'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import type { QueuedVisit } from '../lib/siteVisitQueue'
import { SiteVisitPage } from './SiteVisitPage'

/**
 * «Sahə ziyarəti» on a crew phone whose account changes between the selfie and «Göndər» — a new token written while
 * this screen stays up (an account switch now waits and covers the screen, AuthContext; this is the rule underneath it).
 *
 * The visit belongs to the account whose token the phone held when its selfie was taken (A). It is sent as A
 * (sendVisitAs), and when the line is down it is kept on the phone under A — never as B, who holds the phone by the
 * time «Göndər» is answered.
 *
 * The companion of siteVisit.component.test.tsx, with the same fakes and a signed-in account that can change.
 * Synthetic people and answers.
 */

const A = 'synthetic-a'
const B = 'synthetic-b'

const state = vi.hoisted(() => ({ who: 'synthetic-a', online: true }))
vi.mock('../lib/companyFeatures', async (orig) => ({
  ...(await orig<typeof import('../lib/companyFeatures')>()),
  useCompanyFeature: () => true,
}))
vi.mock('../auth/AuthContext', () => ({ useAuth: () => ({ employeeId: state.who }) }))
vi.mock('../api/attendance', async (orig) => ({
  ...(await orig<typeof import('../api/attendance')>()),
  getMyProfile: vi.fn(async () => ({ status: 200, data: { features: ['site_visits'] } })),
}))

const api = vi.hoisted(() => ({ getMySiteVisits: vi.fn(), recordSiteVisit: vi.fn() }))
vi.mock('../api/siteVisits', () => api)

const geo = vi.hoisted(() => ({ getPosition: vi.fn() }))
vi.mock('../lib/geo', async (orig) => ({ ...(await orig<typeof import('../lib/geo')>()), getPosition: geo.getPosition }))
vi.mock('../lib/mockLocation', () => ({ mockLocationNow: async () => false }))

const queue = vi.hoisted(() => ({ saveVisit: vi.fn(), dropVisit: vi.fn(), visitsOf: vi.fn(), VISITS_CHANGED: 'qrlog:visits-changed' }))
vi.mock('../lib/siteVisitQueue', () => queue)
// The live send goes as the visit's owner (lib/siteVisits.sendVisitAs); here it lands on a fake that records the owner.
vi.mock('../lib/siteVisits', async (orig) => ({
  ...(await orig<typeof import('../lib/siteVisits')>()),
  syncSiteVisits: vi.fn(async () => {}),
  sendVisitAs: (owner: string, body: unknown) => api.recordSiteVisit(body, { asOwner: owner }),
}))

const camera = vi.hoisted(() => ({ getUserMedia: vi.fn(), stop: vi.fn() }))

beforeAll(() => {
  Object.defineProperty(HTMLVideoElement.prototype, 'videoWidth', { configurable: true, get: () => 640 })
  Object.defineProperty(HTMLVideoElement.prototype, 'videoHeight', { configurable: true, get: () => 480 })
  Object.defineProperty(HTMLMediaElement.prototype, 'play', { configurable: true, value: () => Promise.resolve() })
  HTMLCanvasElement.prototype.getContext = (() => ({ drawImage: () => {} })) as unknown as typeof HTMLCanvasElement.prototype.getContext
  HTMLCanvasElement.prototype.toDataURL = () => 'data:image/jpeg;base64,/9j/selfie'
  Object.defineProperty(navigator, 'mediaDevices', { configurable: true, value: { getUserMedia: camera.getUserMedia } })
  Object.defineProperty(navigator, 'onLine', { configurable: true, get: () => state.online })
})

const page = () => <MemoryRouter><SiteVisitPage /></MemoryRouter>

function jwt(sub: string): string {
  const b64 = (o: object) => btoa(JSON.stringify(o)).replace(/=+$/, '').replace(/\+/g, '-').replace(/\//g, '_')
  return `${b64({ alg: 'HS256' })}.${b64({ sub, role: 'Employee' })}.sig`
}

/** The phone now holds `who`: its token, and (a render later) the id React hands the screen. */
function signedIn(who: string) {
  setToken(jwt(who))
  state.who = who
}

/** A takes the selfie; then the phone switches to B while the review («Göndər») is on screen. */
async function selfieAsAThenSwitchToB() {
  const view = render(page())
  fireEvent.click(await screen.findByText('Ziyarəti qeyd et'))
  fireEvent.click(await screen.findByText('Şəkil çək'))
  await screen.findByText('Göndər')
  signedIn(B)
  view.rerender(page())
}

beforeEach(() => {
  signedIn(A)
  state.online = true
  api.getMySiteVisits.mockResolvedValue({ status: 200, data: [] })
  api.recordSiteVisit.mockReset()
  geo.getPosition.mockResolvedValue({
    ok: true as const, receivedAt: Date.now(),
    coords: { latitude: 40.41, longitude: 49.87, accuracy: 18 } as GeolocationCoordinates,
  })
  camera.getUserMedia.mockResolvedValue({ getTracks: () => [{ stop: camera.stop }] })
  queue.visitsOf.mockResolvedValue([])
  queue.saveVisit.mockResolvedValue(undefined)
  queue.dropVisit.mockResolvedValue(undefined)
})

afterEach(() => {
  cleanup()
  vi.clearAllMocks()
  localStorage.clear()
})

describe('a site visit whose account changes between the selfie and «Göndər»', () => {
  it('is sent as A, who took the selfie — not as B', async () => {
    api.recordSiteVisit.mockResolvedValue({ status: 201, data: {} })
    await selfieAsAThenSwitchToB()
    fireEvent.click(screen.getByText('Göndər'))

    await waitFor(() => expect(api.recordSiteVisit).toHaveBeenCalledTimes(1))
    expect(api.recordSiteVisit.mock.calls[0][1]).toEqual({ asOwner: A })
    expect(queue.saveVisit).not.toHaveBeenCalled()
  })

  it('with no answer from the server: kept on the phone under A — not B', async () => {
    api.recordSiteVisit.mockRejectedValue(new TypeError('Failed to fetch'))
    await selfieAsAThenSwitchToB()
    fireEvent.click(screen.getByText('Göndər'))

    await waitFor(() => expect(queue.saveVisit).toHaveBeenCalledTimes(1))
    expect(api.recordSiteVisit.mock.calls[0][1]).toEqual({ asOwner: A })
    const kept = queue.saveVisit.mock.calls[0][0] as QueuedVisit
    expect(kept.employeeId).toBe(A)
    expect(kept.body.offline).toBe(true)
  })

  it('does not start a new visit on A’s stale screen after a switch in another tab', async () => {
    render(page())
    const start = await screen.findByText('Ziyarəti qeyd et')
    setToken(jwt(B))
    fireEvent.click(start)
    expect(geo.getPosition).not.toHaveBeenCalled()
    expect(camera.getUserMedia).not.toHaveBeenCalled()
  })

  it('a switch after GPS but before the selfie cannot turn A’s visit into B’s', async () => {
    render(page())
    fireEvent.click(await screen.findByText('Ziyarəti qeyd et'))
    const capture = await screen.findByText('Şəkil çək')
    // The phone already holds B; the screen has not re-rendered with B yet.
    setToken(jwt(B))
    fireEvent.click(capture)
    expect(screen.queryByText('Göndər')).toBeNull()
    expect(api.recordSiteVisit).not.toHaveBeenCalled()
    expect(queue.saveVisit).not.toHaveBeenCalled()
  })

  it('offline at «Göndər»: nothing sent, kept on the phone under A — not B', async () => {
    await selfieAsAThenSwitchToB()
    state.online = false
    fireEvent.click(screen.getByText('Göndər'))

    await waitFor(() => expect(queue.saveVisit).toHaveBeenCalledTimes(1))
    expect(api.recordSiteVisit).not.toHaveBeenCalled()
    expect((queue.saveVisit.mock.calls[0][0] as QueuedVisit).employeeId).toBe(A)
  })
})

describe('a site visit whose answer comes after the screen was closed', () => {
  /** «Göndər», then the screen closes (the person walks away, or a switch) before the server answers `status`. */
  async function sendThenClose(status: number, data?: unknown) {
    let answer: (r: { status: number; data: unknown }) => void = () => {}
    api.recordSiteVisit.mockReturnValue(new Promise((r) => { answer = r }))
    await selfieAsAThenSwitchToB()
    fireEvent.click(screen.getByText('Göndər'))
    await waitFor(() => expect(api.recordSiteVisit).toHaveBeenCalledTimes(1))
    // While it is on its way, no reload may come: not an app update, not an account switch.
    expect(reloadsHeld()).toBe(true)
    cleanup()
    answer({ status, data: data ?? (status < 300 ? { status: 'Verified' } : {}) })
    await waitFor(() => expect(reloadsHeld()).toBe(false))
  }

  it('the server in trouble (503): kept on the phone under A, not lost', async () => {
    await sendThenClose(503)
    expect(queue.saveVisit).toHaveBeenCalledTimes(1)
    expect((queue.saveVisit.mock.calls[0][0] as QueuedVisit).employeeId).toBe(A)
  })

  it('accepted (201): nothing kept, nothing more to do', async () => {
    await sendThenClose(201)
    expect(queue.saveVisit).not.toHaveBeenCalled()
  })

  it('refused (422): kept under A with its reason — shown in the list, never sent again', async () => {
    await sendThenClose(422, { error: 'NoFace' })
    expect(queue.saveVisit).toHaveBeenCalledTimes(1)
    const kept = queue.saveVisit.mock.calls[0][0] as QueuedVisit
    expect(kept.employeeId).toBe(A)
    expect(kept.refused?.code).toBe('NoFace')
  })

  it('the feature switched off meanwhile (403 FeatureDisabled): nothing kept, as before', async () => {
    await sendThenClose(403, { error: 'FeatureDisabled' })
    expect(queue.saveVisit).not.toHaveBeenCalled()
  })
})

describe('an account switch waiting under its cover for an earlier send', () => {
  it('a visit cannot be sent meanwhile: it would go as the person leaving, with somebody else in the selfie', async () => {
    api.recordSiteVisit.mockResolvedValue({ status: 201, data: {} })
    render(page())
    fireEvent.click(await screen.findByText('Ziyarəti qeyd et'))
    fireEvent.click(await screen.findByText('Şəkil çək'))
    const release = holdReloads()
    try {
      // The switch to B waits (lib/switchReload); this screen is still A's. jsdom cannot do the reload at the end.
      finishSwitch('/home', () => {})
      fireEvent.click(await screen.findByText('Göndər'))
      await new Promise((r) => setTimeout(r, 0))
      expect(api.recordSiteVisit).not.toHaveBeenCalled()
      expect(queue.saveVisit).not.toHaveBeenCalled()
    } finally {
      release()
    }
  })
})
