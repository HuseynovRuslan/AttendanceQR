// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { SiteVisit } from '../../api/siteVisits'
import { SiteVisitsAdminPage } from './SiteVisitsAdminPage'

/**
 * The manager's «Ziyarətlər» screen, rendered: the list with why a visit waits, the selfie only where there is a
 * reason to look, a decision that a rejection must explain, one's own visit never offered, a stale decision reloaded,
 * and a range the server would refuse not sent at all. Only the network and the signed-in person are fake.
 */

const who = vi.hoisted(() => ({ role: 'Admin' as 'Admin' | 'Manager', manage: true, photos: true }))
vi.mock('../../auth/AccessContext', () => ({
  useScopedRole: () => who.role,
  useHolds: (permission: string) => (permission === 'attendance.photos.view' ? who.photos : who.manage),
}))
vi.mock('../../components/EmployeeLink', () => ({ EmployeeLink: ({ name }: { name: string }) => <span>{name}</span> }))
vi.mock('./SiteVisitsMap', () => ({ SiteVisitsMap: ({ visits }: { visits: SiteVisit[] }) => <div>xəritə: {visits.length}</div> }))

const api = vi.hoisted(() => ({
  getSiteVisits: vi.fn(),
  getSiteVisitReviewCount: vi.fn(),
  getSiteVisitPhoto: vi.fn(),
  reviewSiteVisit: vi.fn(),
  getMyLocations: vi.fn(),
  getStructures: vi.fn(),
}))
vi.mock('../../api/siteVisits', () => ({
  getSiteVisits: api.getSiteVisits,
  getSiteVisitReviewCount: api.getSiteVisitReviewCount,
  getSiteVisitPhoto: api.getSiteVisitPhoto,
  reviewSiteVisit: api.reviewSiteVisit,
}))
vi.mock('../../api/admin', () => ({ getMyLocations: api.getMyLocations }))
vi.mock('../../api/access', () => ({ getStructures: api.getStructures }))

function visit(over: Partial<SiteVisit> = {}): SiteVisit {
  return {
    id: 'v1', employeeId: 'e1', employeeName: 'Aysel Məmmədova', position: 'Tibbi nümayəndə', locationName: 'Mərkəz',
    structureName: null, visitedAtUtc: '2026-12-07T06:00:00Z', receivedAtUtc: '2026-12-07T06:00:00Z', faceCheckedAtUtc: null,
    wasOffline: false, clockAdjusted: false, syncedLate: false, latitude: 40.41, longitude: 49.87, accuracyMeters: 14, lowAccuracy: false,
    mockLocation: false, note: 'Aptek', status: 'NeedsReview', faceStatus: 'NoReference', faceScore: null, review: 'None',
    reviewedByName: null, reviewedAtUtc: null, reviewNote: null, photoAvailable: true, photoExpired: false, own: false,
    ...over,
  }
}

const list = (items: SiteVisit[], truncated = false) =>
  ({ status: 200, data: { items, truncated, from: '2026-12-01', to: '2026-12-07' } })

/** The table's row for a person — the name also sits in the person filter's choices. */
const rowOf = (name: string) => within(screen.getByRole('table')).getByText(name).closest('tr') as HTMLElement

/** The last match — the decision panel's own button comes after the row's. */
const last = <T,>(items: T[]): T => items[items.length - 1]

/** Wait until the table holds this person's row. */
const shown = async (name: string) => within(await screen.findByRole('table')).findByText(name)

beforeEach(() => {
  who.role = 'Admin'
  who.manage = true
  who.photos = true
  api.getSiteVisits.mockResolvedValue(list([visit()]))
  api.getSiteVisitReviewCount.mockResolvedValue({ status: 200, data: { count: 1 } })
  api.getMyLocations.mockResolvedValue({ status: 200, data: [{ id: 'b1', name: 'Mərkəz' }] })
  api.getStructures.mockResolvedValue({ status: 200, data: { structures: [{ id: 's1', name: 'Satış' }], unassigned: [] } })
})

afterEach(() => {
  cleanup()
  vi.clearAllMocks()
})

describe('the site visits screen', () => {
  it('opens on the last seven days and says why a visit waits', async () => {
    render(<SiteVisitsAdminPage />)
    await shown('Aysel Məmmədova')
    const query = api.getSiteVisits.mock.calls[0][0]
    expect(query.status).toBe('all')
    expect(query.from < query.to).toBe(true)
    const row = rowOf('Aysel Məmmədova')
    expect(within(row).getByText('Baxılmalıdır')).toBeTruthy()
    expect(within(row).getByText(/etalon şəkli yoxdur/)).toBeTruthy()
    expect(screen.getByText('Baxılmalı (1)')).toBeTruthy()
    expect(screen.getByText('Struktur')).toBeTruthy()
  })

  it('a visit sent more than a day late waits for a decision even with a matching face, and says why', async () => {
    api.getSiteVisits.mockResolvedValue(list([visit({
      status: 'NeedsReview', faceStatus: 'Verified', faceScore: 97, wasOffline: true, syncedLate: true,
      receivedAtUtc: '2026-12-08T09:00:00Z',
    })]))
    render(<SiteVisitsAdminPage />)
    await shown('Aysel Məmmədova')
    const row = rowOf('Aysel Məmmədova')
    expect(within(row).getByText('Baxılmalıdır')).toBeTruthy()
    expect(within(row).getByText(/Serverə 24 saatdan gec çatıb/)).toBeTruthy()
    expect(within(row).getByText('Təsdiqlə')).toBeTruthy()
    expect(within(row).getByText('Şəkli gör')).toBeTruthy()
  })

  it('a verified visit offers neither a photo nor a decision', async () => {
    api.getSiteVisits.mockResolvedValue(list([visit({ status: 'Verified', faceStatus: 'Verified', faceScore: 96, photoAvailable: false })]))
    render(<SiteVisitsAdminPage />)
    const row = rowOf(await shown('Aysel Məmmədova').then((e) => e.textContent!))
    expect(within(row).queryByText('Şəkli gör')).toBeNull()
    expect(within(row).queryByText('Təsdiqlə')).toBeNull()
    expect(within(row).getByText('Üz təsdiqləndi')).toBeTruthy()
  })

  it('approves with an optional note, then reloads the list and the count', async () => {
    api.reviewSiteVisit.mockResolvedValue({ status: 200, data: visit({ status: 'Approved', review: 'Approved' }) })
    render(<SiteVisitsAdminPage />)
    await shown('Aysel Məmmədova')
    fireEvent.click(within(rowOf('Aysel Məmmədova')).getByText('Təsdiqlə'))
    fireEvent.click(last(screen.getAllByText('Təsdiqlə')))
    expect(await screen.findByText('Ziyarət təsdiqləndi.')).toBeTruthy()
    expect(api.reviewSiteVisit).toHaveBeenCalledWith('v1', { approve: true, note: undefined })
    await waitFor(() => expect(api.getSiteVisits).toHaveBeenCalledTimes(2))
    expect(api.getSiteVisitReviewCount).toHaveBeenCalledTimes(2)
  })

  it('a rejection must say why before anything is sent', async () => {
    api.reviewSiteVisit.mockResolvedValue({ status: 200, data: visit({ status: 'Rejected', review: 'Rejected' }) })
    render(<SiteVisitsAdminPage />)
    await shown('Aysel Məmmədova')
    fireEvent.click(within(rowOf('Aysel Məmmədova')).getByText('Rədd et'))
    fireEvent.click(last(screen.getAllByText('Rədd et')))
    expect(await screen.findByText('Rədd etmə səbəbini yazın — işçi onu görəcək.')).toBeTruthy()
    expect(api.reviewSiteVisit).not.toHaveBeenCalled()
    fireEvent.change(screen.getByLabelText('Səbəb (işçi görəcək)'), { target: { value: 'Şəkildə başqası var' } })
    fireEvent.click(last(screen.getAllByText('Rədd et')))
    await screen.findByText('Ziyarət rədd edildi.')
    expect(api.reviewSiteVisit).toHaveBeenCalledWith('v1', { approve: false, note: 'Şəkildə başqası var' })
  })

  it('decided by somebody else meanwhile: says so and reloads', async () => {
    api.reviewSiteVisit.mockResolvedValue({ status: 409, data: { error: 'AlreadyReviewed' } })
    render(<SiteVisitsAdminPage />)
    await shown('Aysel Məmmədova')
    fireEvent.click(within(rowOf('Aysel Məmmədova')).getByText('Təsdiqlə'))
    fireEvent.click(last(screen.getAllByText('Təsdiqlə')))
    expect(await screen.findByText('Bu ziyarət barədə artıq qərar verilib.')).toBeTruthy()
    await waitFor(() => expect(api.getSiteVisits).toHaveBeenCalledTimes(2))
  })

  it('one’s own visit is shown and never offered for a decision; no right to decide, no buttons', async () => {
    api.getSiteVisits.mockResolvedValue(list([visit({ employeeName: 'Rəhbərin özü', own: true })]))
    render(<SiteVisitsAdminPage />)
    await shown('Rəhbərin özü')
    const own = rowOf('Rəhbərin özü')
    expect(within(own).queryByText('Təsdiqlə')).toBeNull()
    expect(within(own).getByText(/başqası qərar verir/)).toBeTruthy()
    cleanup()

    who.manage = false
    api.getSiteVisits.mockResolvedValue(list([visit()]))
    render(<SiteVisitsAdminPage />)
    await shown('Aysel Məmmədova')
    expect(within(rowOf('Aysel Məmmədova')).queryByText('Təsdiqlə')).toBeNull()
  })

  it('opens the selfie beside the reference, named as a visit', async () => {
    api.getSiteVisitPhoto.mockResolvedValue({ status: 200, data: { visitPhotoUrl: 'https://p/v.jpg', referencePhotoUrl: 'https://p/r.jpg' } })
    render(<SiteVisitsAdminPage />)
    await shown('Aysel Məmmədova')
    fireEvent.click(within(rowOf('Aysel Məmmədova')).getByText('Şəkli gör'))
    expect(await screen.findByAltText('Ziyarət şəkli')).toBeTruthy()
    expect(screen.getByAltText('Referans şəkli')).toBeTruthy()
  })

  it('a selfie past retention: says it was deleted', async () => {
    api.getSiteVisitPhoto.mockResolvedValue({ status: 410, data: { error: 'PhotoExpired' } })
    render(<SiteVisitsAdminPage />)
    await shown('Aysel Məmmədova')
    fireEvent.click(within(rowOf('Aysel Məmmədova')).getByText('Şəkli gör'))
    expect(await screen.findByText(/saxlanma müddəti bitib/)).toBeTruthy()
  })

  it('without the right to see photos there is no photo button', async () => {
    who.photos = false
    render(<SiteVisitsAdminPage />)
    await shown('Aysel Məmmədova')
    expect(within(rowOf('Aysel Məmmədova')).queryByText('Şəkli gör')).toBeNull()
  })

  it('a range the server would refuse is not sent', async () => {
    render(<SiteVisitsAdminPage />)
    await shown('Aysel Məmmədova')
    api.getSiteVisits.mockClear()
    fireEvent.change(screen.getByLabelText('Tarixdən'), { target: { value: '2026-01-01' } })
    expect(await screen.findByText(/Ən çox 92 günlük aralıq/)).toBeTruthy()
    expect(api.getSiteVisits).not.toHaveBeenCalled()
  })

  it('switched off: says the past visits stay as they are', async () => {
    api.getSiteVisits.mockResolvedValue({ status: 403, data: { error: 'FeatureDisabled', feature: 'site_visits' } })
    render(<SiteVisitsAdminPage />)
    expect(await screen.findByText(/aktiv deyil\. Əvvəl qeyd olunmuş ziyarətlər silinmir/)).toBeTruthy()
  })

  it('a branch manager is not offered the structure filter', async () => {
    who.role = 'Manager'
    render(<SiteVisitsAdminPage />)
    await shown('Aysel Məmmədova')
    expect(screen.queryByText('Struktur')).toBeNull()
    expect(api.getStructures).not.toHaveBeenCalled()
  })

  it('the map shows the same visits as the list', async () => {
    render(<SiteVisitsAdminPage />)
    await shown('Aysel Məmmədova')
    fireEvent.click(screen.getByText('Xəritə'))
    expect(screen.getByText('xəritə: 1')).toBeTruthy()
  })
})
