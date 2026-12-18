// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { setToken } from '../api/client'
import type { SiteVisit } from '../api/siteVisits'
import type { QueuedVisit } from '../lib/siteVisitQueue'
import { SiteVisitPage } from './SiteVisitPage'

/**
 * The visitor's «Ziyarətlər» screen, rendered: position first and the camera after it, a fake GPS stopped before the
 * camera opens, a face that did not pass sending them back to the camera, and a visit that cannot be sent kept on the
 * phone instead of lost. The network, the GPS, the camera and the phone's storage are fake; the screen is not.
 */

const state = vi.hoisted(() => ({ enabled: true, mock: false as boolean | null, online: true }))
vi.mock('../lib/companyFeatures', async (orig) => ({
  ...(await orig<typeof import('../lib/companyFeatures')>()),
  useCompanyFeature: () => state.enabled,
}))
vi.mock('../auth/AuthContext', () => ({ useAuth: () => ({ employeeId: 'me' }) }))
/** The phone's token for 'me' — a visit's owner is read from it when the selfie is taken. */
const myToken = `${btoa(JSON.stringify({ alg: 'HS256' }))}.${btoa(JSON.stringify({ sub: 'me', role: 'Employee' })).replace(/=+$/, '')}.sig`
// Read once when the phone does not know the company's switches (lib/companyFeatureScreen) — never the real network.
const profile = vi.hoisted(() => ({
  getMyProfile: vi.fn(async (): Promise<{ status: number; data: { features: string[] } }> => ({ status: 200, data: { features: [] } })),
}))
vi.mock('../api/attendance', async (orig) => ({ ...(await orig<typeof import('../api/attendance')>()), getMyProfile: profile.getMyProfile }))

const api = vi.hoisted(() => ({ getMySiteVisits: vi.fn(), recordSiteVisit: vi.fn() }))
vi.mock('../api/siteVisits', () => api)

const geo = vi.hoisted(() => ({ getPosition: vi.fn() }))
vi.mock('../lib/geo', async (orig) => ({ ...(await orig<typeof import('../lib/geo')>()), getPosition: geo.getPosition }))
vi.mock('../lib/mockLocation', () => ({ mockLocationNow: async () => state.mock }))

const queue = vi.hoisted(() => ({ saveVisit: vi.fn(), dropVisit: vi.fn(), visitsOf: vi.fn(), VISITS_CHANGED: 'qrlog:visits-changed' }))
vi.mock('../lib/siteVisitQueue', () => queue)
const sync = vi.hoisted(() => ({ syncSiteVisits: vi.fn(async () => {}) }))
// The live send goes as the visit's owner (lib/siteVisits.sendVisitAs); here it lands on the same fake as before, with
// the owner as its second argument.
vi.mock('../lib/siteVisits', async (orig) => ({
  ...(await orig<typeof import('../lib/siteVisits')>()),
  syncSiteVisits: sync.syncSiteVisits,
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

function visit(over: Partial<SiteVisit> = {}): SiteVisit {
  return {
    id: 's1', employeeId: 'me', employeeName: 'Sınaq İşçi', position: null, locationName: 'Ofis', structureName: null,
    visitedAtUtc: '2026-12-07T06:00:00Z', receivedAtUtc: '2026-12-07T06:00:00Z', faceCheckedAtUtc: '2026-12-07T06:00:01Z',
    wasOffline: false, clockAdjusted: false, syncedLate: false, latitude: 40.41, longitude: 49.87, accuracyMeters: 12, lowAccuracy: false,
    mockLocation: false, note: null, status: 'Verified', faceStatus: 'Verified', faceScore: 97, review: 'None',
    reviewedByName: null, reviewedAtUtc: null, reviewNote: null, photoAvailable: false, photoExpired: false, own: true,
    ...over,
  }
}

const fix = (accuracy = 18) => ({
  ok: true as const, receivedAt: Date.now(),
  coords: { latitude: 40.41, longitude: 49.87, accuracy } as GeolocationCoordinates,
})

function renderPage() {
  return render(<MemoryRouter><SiteVisitPage /></MemoryRouter>)
}

/** Through position and camera to the moment of sending. */
async function toReview() {
  fireEvent.click(await screen.findByText('Ziyarəti qeyd et'))
  fireEvent.click(await screen.findByText('Şəkil çək'))
  await screen.findByText('Göndər')
}

beforeEach(() => {
  setToken(myToken)
  state.enabled = true
  state.mock = false
  state.online = true
  api.getMySiteVisits.mockResolvedValue({ status: 200, data: [] })
  api.recordSiteVisit.mockReset()
  geo.getPosition.mockResolvedValue(fix())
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

describe('the site visit screen', () => {
  it('switched off: asks the profile once, then says so — and asks the module nothing', async () => {
    state.enabled = false
    renderPage()
    expect(await screen.findByText('Ziyarət qeydi şirkətiniz üçün aktiv deyil.')).toBeTruthy()
    expect(screen.queryByText('Ziyarəti qeyd et')).toBeNull()
    expect(profile.getMyProfile).toHaveBeenCalledTimes(1)
    expect(api.getMySiteVisits).not.toHaveBeenCalled()
  })

  it('opened cold — a link, the app reopened on this page: «not active» is not said before the server is asked', async () => {
    // The phone has no answer for this person yet; the module IS on. The profile read is what fills the switches in.
    state.enabled = false
    let answer!: () => void
    profile.getMyProfile.mockImplementationOnce(() => new Promise((resolve) => {
      answer = () => {
        state.enabled = true
        resolve({ status: 200, data: { features: ['site_visits'] } })
      }
    }))
    api.getMySiteVisits.mockResolvedValue({ status: 200, data: [] })
    renderPage()

    expect(screen.getByText('Yüklənir…')).toBeTruthy()
    expect(screen.queryByText('Ziyarət qeydi şirkətiniz üçün aktiv deyil.')).toBeNull()
    expect(screen.queryByText('Ziyarəti qeyd et')).toBeNull()

    await act(async () => answer())
    expect(await screen.findByText('Ziyarəti qeyd et')).toBeTruthy()
    expect(screen.queryByText('Ziyarət qeydi şirkətiniz üçün aktiv deyil.')).toBeNull()
    expect(api.getMySiteVisits).toHaveBeenCalled()
  })

  it('known to be on: opens at once, without asking the profile', async () => {
    api.getMySiteVisits.mockResolvedValue({ status: 200, data: [] })
    renderPage()
    expect(screen.getByText('Ziyarəti qeyd et')).toBeTruthy()
    expect(profile.getMyProfile).not.toHaveBeenCalled()
    await waitFor(() => expect(api.getMySiteVisits).toHaveBeenCalled())
  })

  it('records a visit: position, then the camera, then one send with everything the server needs', async () => {
    api.recordSiteVisit.mockResolvedValue({ status: 201, data: visit() })
    renderPage()
    await toReview()
    expect(geo.getPosition).toHaveBeenCalledTimes(1)
    expect(camera.getUserMedia).toHaveBeenCalledWith({ video: { facingMode: 'user' }, audio: false })
    expect(screen.getByText('Yer dəqiqliyi: ±18 m')).toBeTruthy()
    fireEvent.change(screen.getByLabelText(/Qeyd/), { target: { value: '  Aptek «Şəfa», sifariş  ' } })
    fireEvent.click(screen.getByText('Göndər'))

    expect(await screen.findByText('Ziyarət qeyd olundu ✓')).toBeTruthy()
    const sent = api.recordSiteVisit.mock.calls[0][0]
    expect(sent).toMatchObject({
      latitude: 40.41, longitude: 49.87, accuracyMeters: 18, offline: false, mockLocation: false,
      note: 'Aptek «Şəfa», sifariş', photoBase64: 'data:image/jpeg;base64,/9j/selfie',
    })
    expect(sent.clientVisitId).toMatch(/[0-9a-f-]{36}/)
    // Sent as the person who took the selfie — never as whoever happens to be signed in when it leaves.
    expect(api.recordSiteVisit.mock.calls[0][1]).toEqual({ asOwner: 'me' })
    // The camera is let go of once the selfie is taken.
    expect(camera.stop).toHaveBeenCalled()
  })

  it('a poor position is said before sending, and still sent', async () => {
    geo.getPosition.mockResolvedValue(fix(260))
    api.recordSiteVisit.mockResolvedValue({ status: 201, data: visit({ lowAccuracy: true }) })
    renderPage()
    await toReview()
    expect(screen.getByText(/±260 m — ziyarət qeyd olunacaq, rəhbər bunu görəcək/)).toBeTruthy()
    fireEvent.click(screen.getByText('Göndər'))
    await screen.findByText('Ziyarət qeyd olundu ✓')
  })

  it('no position: the GPS help, and the camera is never opened', async () => {
    geo.getPosition.mockResolvedValue({ ok: false, kind: 'denied' })
    renderPage()
    fireEvent.click(await screen.findByText('Ziyarəti qeyd et'))
    expect(await screen.findByText('Məkan icazəsi verilməyib')).toBeTruthy()
    expect(camera.getUserMedia).not.toHaveBeenCalled()
    expect(screen.queryByText('Şəkil çək')).toBeNull()
  })

  it('a fake GPS app is stopped before the camera opens', async () => {
    state.mock = true
    renderPage()
    fireEvent.click(await screen.findByText('Ziyarəti qeyd et'))
    expect(await screen.findByText(/saxta GPS tətbiqi işləyir/)).toBeTruthy()
    expect(camera.getUserMedia).not.toHaveBeenCalled()
  })

  it('a face that did not pass: back to the camera, and the next selfie is a new visit', async () => {
    api.recordSiteVisit
      .mockResolvedValueOnce({ status: 422, data: { error: 'FaceMismatch' } })
      .mockResolvedValueOnce({ status: 201, data: visit() })
    renderPage()
    await toReview()
    fireEvent.click(screen.getByText('Göndər'))
    expect(await screen.findByText(/əsas şəklinizlə uyğun gəlmədi/)).toBeTruthy()
    fireEvent.click(await screen.findByText('Şəkil çək'))
    fireEvent.click(await screen.findByText('Göndər'))
    await screen.findByText('Ziyarət qeyd olundu ✓')
    const [first, second] = api.recordSiteVisit.mock.calls.map((c) => c[0].clientVisitId)
    expect(first).not.toBe(second)
  })

  it('no reference photo: recorded, and the person is told a manager will look', async () => {
    api.recordSiteVisit.mockResolvedValue({ status: 201, data: visit({ status: 'NeedsReview', faceStatus: 'NoReference' }) })
    renderPage()
    await toReview()
    fireEvent.click(screen.getByText('Göndər'))
    expect(await screen.findByText(/Rəhbəriniz baxıb təsdiqləyəcək/)).toBeTruthy()
  })

  it('no answer from the server: the visit is kept on the phone, never lost', async () => {
    api.recordSiteVisit.mockRejectedValue(new TypeError('Failed to fetch'))
    renderPage()
    await toReview()
    fireEvent.click(screen.getByText('Göndər'))
    expect(await screen.findByText(/İnternet yoxdur — ziyarət telefonda saxlanıldı/)).toBeTruthy()
    const kept = queue.saveVisit.mock.calls[0][0] as QueuedVisit
    expect(kept.employeeId).toBe('me')
    expect(kept.body.offline).toBe(true)
    expect(kept.body.clientVisitId).toBe(api.recordSiteVisit.mock.calls[0][0].clientVisitId)
    expect(sync.syncSiteVisits).toHaveBeenCalled()
  })

  it('the server cannot take it (5xx) with the line up: kept on the phone — and not blamed on the employee’s internet', async () => {
    api.recordSiteVisit.mockResolvedValue({ status: 503, data: { error: 'PhotoStoreFailed' } })
    renderPage()
    await toReview()
    fireEvent.click(screen.getByText('Göndər'))
    expect(await screen.findByText(/Server ziyarəti indi qəbul edə bilmədi — ziyarət telefonda saxlanıldı/)).toBeTruthy()
    expect(screen.queryByText(/İnternet yoxdur — ziyarət/)).toBeNull()
    expect(queue.saveVisit).toHaveBeenCalledTimes(1)
    expect((queue.saveVisit.mock.calls[0][0] as QueuedVisit).body.clientVisitId).toBe(api.recordSiteVisit.mock.calls[0][0].clientVisitId)
  })

  it('offline: nothing is sent, the visit goes straight onto the phone', async () => {
    state.online = false
    renderPage()
    expect(await screen.findByText(/İnternet yoxdur\. Ziyarəti yenə qeyd edə bilərsiniz/)).toBeTruthy()
    await toReview()
    fireEvent.click(screen.getByText('Göndər'))
    await screen.findByText(/telefonda saxlanıldı/)
    expect(api.recordSiteVisit).not.toHaveBeenCalled()
    expect(queue.saveVisit).toHaveBeenCalledTimes(1)
  })

  it('when the phone cannot keep it either, it says so and the selfie stays to send again', async () => {
    api.recordSiteVisit.mockRejectedValue(new TypeError('Failed to fetch'))
    queue.saveVisit.mockRejectedValue(new DOMException('full', 'QuotaExceededError'))
    renderPage()
    await toReview()
    fireEvent.click(screen.getByText('Göndər'))
    expect(await screen.findByText(/telefonda da saxlanıla bilmədi/)).toBeTruthy()
    expect(screen.getByText('Göndər')).toBeTruthy()
    expect(screen.queryByText(/telefonda saxlanıldı\./)).toBeNull()
  })

  it('lists one’s visits, the ones still on the phone, and a refused one until it is closed', async () => {
    api.getMySiteVisits.mockResolvedValue({
      status: 200,
      data: [
        visit({ id: 'a', note: 'Klinika', status: 'Pending', faceStatus: 'Pending', wasOffline: true }),
        visit({ id: 'b', status: 'Rejected', review: 'Rejected', reviewNote: 'Şəkil aydın deyil' }),
      ],
    })
    queue.visitsOf.mockResolvedValue([
      { employeeId: 'me', body: { clientVisitId: 'q1', capturedAtUtc: '2026-12-07T05:00:00Z', note: 'Gözləyən' }, queuedAtMs: 1, attempts: 0, nextAttemptAtMs: 1 },
      { employeeId: 'me', body: { clientVisitId: 'q2', capturedAtUtc: '2026-12-07T04:00:00Z', note: null }, queuedAtMs: 0, attempts: 0, nextAttemptAtMs: 0, refused: { code: 'MockLocation', atMs: 1 } },
    ])
    renderPage()
    expect(await screen.findByText('Klinika')).toBeTruthy()
    expect(screen.getByText('Üz yoxlanılır')).toBeTruthy()
    expect(screen.getByText('İnternetsiz qeyd olunub')).toBeTruthy()
    expect(screen.getByText('Rəhbərin qeydi: Şəkil aydın deyil')).toBeTruthy()
    expect(screen.getByText('Telefonda gözləyir')).toBeTruthy()
    expect(screen.getByText('Qəbul olunmadı')).toBeTruthy()
    fireEvent.click(screen.getAllByText('Bağla')[0])
    await waitFor(() => expect(queue.dropVisit).toHaveBeenCalledWith('q2'))
  })
})
