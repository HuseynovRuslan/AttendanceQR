// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { SuperTenantDetail } from '../../../api/admin'
import { FeaturesCard } from './FeaturesCard'

/**
 * «Funksiyalar»: the company's opt-in features, one switch each — off until switched, each on its own, refused to an
 * operator who does not manage companies, and a failed switch says so instead of pretending.
 */

const api = vi.hoisted(() => ({ setSuperTenantFeature: vi.fn() }))
vi.mock('../../../api/admin', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../../api/admin')>()),
  ...api,
}))

function detail(enabled: string[] = []): SuperTenantDetail {
  const feature = (key: string, label: string) => ({ key, label, description: `${label} haqqında`, enabled: enabled.includes(key) })
  return {
    id: 'c1', slug: 'c1', displayName: 'Müştəri', name: 'Müştəri', color: null, logoUrl: null, host: 'c1.qrlog.az',
    isActive: true, createdAtUtc: '2026-12-01T08:00:00Z', employeeCount: 23, locationCount: 2, checkInsThisMonth: 100,
    lastScanDate: null, scannedToday: false, hasAdmin: true, taxId: null, industry: null, contactName: null,
    contactEmail: null, contactPhone: null, inviteSentAtUtc: null, inviteAccepted: null, plan: null, maxEmployees: null,
    maxLocations: null, monthlyPriceOverride: null, trialEndsAtUtc: null, disabledFeatures: [], admins: [],
    recentActions: [], selfCorrections: { last90Days: 0, latest: [] },
    optInFeatures: [
      feature('site_visits', 'Sahə ziyarəti'),
      feature('hourly_leave', 'Saatlıq icazə'),
      feature('exit_face_check', 'Çıxışda üz yoxlaması'),
    ],
  }
}

beforeEach(() => {
  api.setSuperTenantFeature.mockResolvedValue({ status: 200, data: { id: 'c1', key: 'hourly_leave', enabled: true, enabledFeatures: ['hourly_leave'], changed: true } })
})
afterEach(() => { cleanup(); vi.clearAllMocks() })

describe('FeaturesCard', () => {
  it('draws one switch per feature with its state in words, all off by default', () => {
    render(<FeaturesCard t={detail()} canManage onChanged={() => {}} />)
    const switches = screen.getAllByRole('switch')
    expect(switches).toHaveLength(3)
    for (const s of switches) expect(s.getAttribute('aria-checked')).toBe('false')
    expect(screen.getAllByText('Bağlı')).toHaveLength(3)
  })

  it('switches exactly the one that was pressed and reloads the company', async () => {
    const onChanged = vi.fn()
    render(<FeaturesCard t={detail(['site_visits'])} canManage onChanged={onChanged} />)
    expect(screen.getByRole('switch', { name: 'Sahə ziyarəti' }).getAttribute('aria-checked')).toBe('true')

    fireEvent.click(screen.getByRole('switch', { name: 'Saatlıq icazə' }))
    await waitFor(() => expect(onChanged).toHaveBeenCalledTimes(1))
    expect(api.setSuperTenantFeature).toHaveBeenCalledWith('c1', 'hourly_leave', true)

    fireEvent.click(screen.getByRole('switch', { name: 'Sahə ziyarəti' }))
    await waitFor(() => expect(api.setSuperTenantFeature).toHaveBeenLastCalledWith('c1', 'site_visits', false))
  })

  it('lets an operator who does not manage companies see the state but not change it', () => {
    render(<FeaturesCard t={detail(['hourly_leave'])} canManage={false} onChanged={() => {}} />)
    for (const s of screen.getAllByRole('switch')) expect((s as HTMLButtonElement).disabled).toBe(true)
    fireEvent.click(screen.getByRole('switch', { name: 'Saatlıq icazə' }))
    expect(api.setSuperTenantFeature).not.toHaveBeenCalled()
    expect(screen.getByText('Açıq')).toBeTruthy()
  })

  it('says so when the switch did not go through, and does not reload as if it had', async () => {
    api.setSuperTenantFeature.mockResolvedValueOnce({ status: 500, data: { error: 'boom' } })
    const onChanged = vi.fn()
    render(<FeaturesCard t={detail()} canManage onChanged={onChanged} />)
    fireEvent.click(screen.getByRole('switch', { name: 'Çıxışda üz yoxlaması' }))
    expect((await screen.findByRole('alert')).textContent).toContain('Dəyişmək alınmadı')
    expect(onChanged).not.toHaveBeenCalled()

    api.setSuperTenantFeature.mockRejectedValueOnce(new Error('offline'))
    fireEvent.click(screen.getByRole('switch', { name: 'Çıxışda üz yoxlaması' }))
    expect((await screen.findByRole('alert')).textContent).toContain('Bağlantı alınmadı')
  })
})
