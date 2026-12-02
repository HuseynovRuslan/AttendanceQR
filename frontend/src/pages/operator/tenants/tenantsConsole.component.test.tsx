// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, within } from '@testing-library/react'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { SuperTenant } from '../../../api/admin'
import { TenantsListPage } from './TenantsListPage'
import { NewTenantPage } from './NewTenantPage'

/**
 * The redesigned «Şirkətlər» screens: the numbers on the cards, the tabs and filters, selecting companies and
 * switching them off together (then back), and the registration form's own checks before anything is sent.
 */

const api = vi.hoisted(() => ({
  getSuperTenants: vi.fn(),
  bulkSetTenantActive: vi.fn(),
  createTenant: vi.fn(),
  getIndustries: vi.fn(async () => ({ status: 200, data: ['Tikinti', 'Digər'] })),
}))

vi.mock('../OperatorContext', () => ({ useCan: () => true }))
vi.mock('../../../api/admin', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../../api/admin')>()),
  ...api,
}))

function company(i: number, name: string, over: Partial<SuperTenant> = {}): SuperTenant {
  return {
    id: `t${i}`, slug: `s${i}`, displayName: name, color: null, logoUrl: null, isActive: true,
    createdAtUtc: '2026-07-13T08:00:00Z', host: `s${i}.qrlog.az`, employeeCount: 10 * i, locationCount: i,
    lastScanDate: '2026-11-30', scannedToday: true, hasAdmin: true, plan: null, maxEmployees: null, maxLocations: null,
    monthlyPriceOverride: null, trialEndsAtUtc: null, disabledFeatures: [], taxId: null, industry: null,
    contactName: null, contactEmail: null, contactPhone: null, inviteSentAtUtc: null, ...over,
  }
}

let passive = new Set<string>()
const seed = () => [
  company(1, 'Green Garden'),
  company(2, 'EastCaf'),
  company(3, 'CleanFix'),
  company(4, 'Pizza Time', { lastScanDate: null, scannedToday: false }),
].map((t) => ({ ...t, isActive: !passive.has(t.id) }))

beforeEach(() => {
  passive = new Set()
  api.getSuperTenants.mockImplementation(async () => ({ status: 200, data: seed() }))
  api.bulkSetTenantActive.mockImplementation(async (ids: string[], isActive: boolean) => {
    for (const id of ids) {
      if (isActive) passive.delete(id)
      else passive.add(id)
    }
    return { status: 200, data: { isActive, updated: ids, skipped: [] } }
  })
})
afterEach(() => { cleanup(); vi.clearAllMocks() })

function renderAt(path: string) {
  return render(
    <MemoryRouter initialEntries={[path]}>
      <Routes>
        <Route path="/tenants" element={<TenantsListPage />} />
        <Route path="/tenants/new" element={<NewTenantPage />} />
        <Route path="/tenants/:id" element={<div>details</div>} />
      </Routes>
    </MemoryRouter>,
  )
}

describe('operator console: the companies list', () => {
  it('adds up the cards and names the company that has never scanned', async () => {
    renderAt('/tenants')
    expect(await screen.findByText('Green Garden')).toBeTruthy()
    expect(screen.getByText('4 şirkətin hamısı aktivdir')).toBeTruthy()
    expect(screen.getByText('100')).toBeTruthy() // 10 + 20 + 30 + 40 people
    expect(screen.getByText('3 / 4')).toBeTruthy() // scanned today
    expect(screen.getByText('1 şirkətdə hələ skan yoxdur.')).toBeTruthy()
    expect(screen.getByText(/Pizza Time şirkətinin ilk skanını izləyin/)).toBeTruthy()
  })

  it('narrows to the companies with no scan and says how many are hidden', async () => {
    renderAt('/tenants?scan=never')
    expect(await screen.findByText('Pizza Time', { selector: 'a' })).toBeTruthy()
    expect(screen.queryByText('Green Garden')).toBeNull()
    expect(screen.getByText('Son skan: Yoxdur')).toBeTruthy()
    expect(screen.getByText(/3 şirkət filtrlərə görə gizlədilir/)).toBeTruthy()
  })

  it('says nothing matched, and the filters can be cleared from there', async () => {
    renderAt('/tenants?status=passive')
    expect(await screen.findByText('Uyğun şirkət tapılmadı')).toBeTruthy()
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Filtrləri təmizlə' })) })
    expect(await screen.findByText('Green Garden')).toBeTruthy()
  })

  it('switches a selection off after the confirmation, and «Geri qaytar» undoes it', async () => {
    renderAt('/tenants')
    await screen.findByText('Green Garden')
    await act(async () => { fireEvent.click(screen.getByRole('checkbox', { name: 'Green Garden — seç' })) })
    await act(async () => { fireEvent.click(screen.getByRole('checkbox', { name: 'EastCaf — seç' })) })
    expect(screen.getByText('2 şirkət seçilib')).toBeTruthy()

    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Passiv et' })) })
    const dialog = screen.getByRole('dialog')
    expect(within(dialog).getByText('2 şirkəti passiv etmək istəyirsiniz?')).toBeTruthy()
    expect(within(dialog).getByText('Ümumi təsir: 30 işçi · 3 filial')).toBeTruthy()
    await act(async () => { fireEvent.click(within(dialog).getByRole('button', { name: '2 şirkəti passiv et' })) })

    expect(api.bulkSetTenantActive).toHaveBeenCalledWith(['t1', 't2'], false)
    expect(await screen.findByText('2 şirkət passiv edildi')).toBeTruthy()
    expect(screen.getByText('2 aktiv · 2 passiv şirkət')).toBeTruthy()

    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Geri qaytar' })) })
    expect(api.bulkSetTenantActive).toHaveBeenLastCalledWith(['t1', 't2'], true)
    expect(await screen.findByText('4 şirkətin hamısı aktivdir')).toBeTruthy()
  })

  it('shows the failure and tries again on request', async () => {
    api.getSuperTenants.mockImplementationOnce(async () => ({ status: 500, data: { error: 'x' } }))
    renderAt('/tenants')
    expect(await screen.findByText('Şirkət siyahısı yüklənmədi')).toBeTruthy()
    expect(screen.getByText('Bağlantı qurulmadı.')).toBeTruthy()
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Yenidən cəhd et' })) })
    expect(await screen.findByText('Green Garden')).toBeTruthy()
  })
})

describe('operator console: «Yeni şirkət»', () => {
  it('names every field to fix before anything is sent', async () => {
    renderAt('/tenants/new')
    await act(async () => { fireEvent.change(screen.getByLabelText('E-poçt ünvanı *'), { target: { value: 'admin@' } }) })
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Şirkəti yarat' })) })

    expect(screen.getByText('3 sahəni düzəldin')).toBeTruthy()
    expect(screen.getByText('Şirkətin adını daxil edin, məsul şəxsin adını daxil edin və e-poçt ünvanını düzgün formatda yazın.')).toBeTruthy()
    expect(screen.getByText('Düzgün e-poçt ünvanı daxil edin.')).toBeTruthy()
    expect(api.createTenant).not.toHaveBeenCalled()
  })

  it('sends the profile, the responsible person and the status, and shows the invitation went out', async () => {
    api.createTenant.mockImplementation(async (input: { slug: string; displayName: string; contactEmail: string; isActive: boolean }) => ({
      status: 200,
      data: {
        id: 'n1', slug: input.slug, displayName: input.displayName, host: 'x', isActive: input.isActive, adminId: 'a',
        adminName: 'Aysel Həsənova', adminPhone: '501234567', adminEmail: input.contactEmail, tempPin: '4821',
        inviteSent: true, inviteError: null,
      },
    }))
    renderAt('/tenants/new')
    const type = async (label: string, value: string) => {
      await act(async () => { fireEvent.change(screen.getByLabelText(label), { target: { value } }) })
    }
    await type('Şirkətin adı *', 'Nümunə Şirkət MMC')
    await type('VÖEN', '1234567890')
    await type('Məsul şəxsin adı *', 'Aysel Həsənova')
    await type('E-poçt ünvanı *', 'aysel@numune.az')
    await type('Telefon nömrəsi', '050 123 45 67')
    await act(async () => { fireEvent.click(screen.getByRole('radio', { name: 'Passiv' })) })
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Şirkəti yarat' })) })

    expect(api.createTenant).toHaveBeenCalledWith(expect.objectContaining({
      slug: 'numune-sirket-mmc',
      displayName: 'Nümunə Şirkət MMC',
      taxId: '1234567890',
      contactName: 'Aysel Həsənova',
      contactEmail: 'aysel@numune.az',
      contactPhone: '+994501234567',
      isActive: false,
    }))
    expect(await screen.findByText('Şirkət uğurla yaradıldı')).toBeTruthy()
    expect(screen.getByText('Giriş dəvəti aysel@numune.az ünvanına göndərildi.')).toBeTruthy()
  })
})
