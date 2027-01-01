// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { NotificationPreferences } from '../../../api/notificationCenter'
import type { MyAccess } from '../../../api/me'
import { canOpen, pagesAfterSwitch } from '../../../lib/panelAccess'
import { readPanelPrefs, updatePanelPrefs } from '../panelPrefs'
import { SettingsPage } from './SettingsPage'

const now = vi.hoisted(() => ({
  role: 'Admin' as 'Admin' | 'Manager' | 'Employee', access: null as unknown, visit: null as unknown,
  logout: vi.fn(), saveToken: vi.fn(),
  prefs: null as unknown, getPreferences: vi.fn(), savePreferences: vi.fn(), changePassword: vi.fn(), enablePush: vi.fn(),
}))
vi.mock('../../../auth/AuthContext', () => ({ useAuth: () => ({ role: now.role, email: 'admin@example.com', logout: now.logout, saveToken: now.saveToken }) }))
vi.mock('../../../auth/AccessContext', () => ({ useAccess: () => ({ access: now.access }) }))
vi.mock('../../../api/client', async (importOriginal) => ({ ...(await importOriginal<typeof import('../../../api/client')>()), getImpersonation: () => now.visit }))
vi.mock('../../../branding/BrandingContext', () => ({ useBranding: () => ({ displayName: 'Dalğa MMC', color: null, logoUrl: null }) }))
vi.mock('../../../api/notificationCenter', () => ({ getPreferences: now.getPreferences, savePreferences: now.savePreferences }))
vi.mock('../../../api/auth', () => ({ changePassword: now.changePassword }))
vi.mock('../../../lib/push', () => ({
  pushSupported: () => true, pushPermission: () => 'granted', isSubscribed: async () => false,
  enablePush: now.enablePush, disablePush: vi.fn(), sendTestPush: vi.fn(), TEST_PUSH_TRANSIENT: '',
}))

const PREFS: NotificationPreferences = {
  category: 'attendance', eligible: true, companyWide: true, branchMode: 'all', locationIds: [], updatedAtUtc: null,
  types: [
    { key: 'checkin', label: 'İşçi gəldi', description: 'Giriş edəndə', enabled: true },
    { key: 'late', label: 'İşçi gecikdi', description: 'Növbəsinə gecikəndə', enabled: false },
  ],
  channels: { inApp: true, push: false, web: true },
  branches: [{ id: 'a', name: 'Nərimanov', structureId: null, structureName: null }, { id: 'b', name: 'Xətai', structureId: null, structureName: null }],
} as NotificationPreferences

const show = (address = '/admin/settings') => render(<MemoryRouter initialEntries={[address]}><SettingsPage /></MemoryRouter>)
const card = (name: string) => within(screen.getByRole('region', { name }))

beforeEach(() => {
  localStorage.clear()
  now.role = 'Admin'
  now.access = null
  now.visit = null
  now.enablePush.mockReset().mockResolvedValue('ok')
  for (const mock of [now.logout, now.saveToken, now.savePreferences, now.changePassword]) mock.mockReset()
  now.getPreferences.mockReset().mockResolvedValue({ status: 200, data: PREFS })
})
afterEach(cleanup)

describe('who may open «Ayarlar»', () => {
  it('is everybody in the panel, whatever their role', () => {
    expect(canOpen('settings', 'Admin', null)).toBe(true)
    expect(canOpen('settings', 'Manager', null)).toBe(true)
    expect(canOpen('settings', 'Employee', { panel: true, permissions: [], mode: 'Enforced' })).toBe(true)
    expect(canOpen('settings', 'Employee', { panel: false, permissions: [] })).toBe(false)
  })

  it('and it is never announced as a page that opens later', () => {
    expect(pagesAfterSwitch('Employee', { panel: true, permissions: [], mode: 'Shadow' }).has('settings')).toBe(false)
  })
})

describe('«Ayarlar»', () => {
  it('shows a manager only the company pages a manager may open', async () => {
    now.role = 'Manager'
    show()
    expect(card('Şirkət').getAllByRole('link').map((link) => link.getAttribute('href'))).toEqual(['/admin/locations'])
    await screen.findByText('İşçi gəldi')
  })

  it('narrows the menu by the same choice as the button in the menu', async () => {
    show()
    const narrow = screen.getByRole('switch', { name: /Yığcam menyu/ })
    fireEvent.click(narrow)
    expect(readPanelPrefs().narrow).toBe(true)
    updatePanelPrefs({ narrow: false })
    await waitFor(() => expect(narrow.getAttribute('aria-checked')).toBe('false'))
  })

  it('gives the tables their first columns back', () => {
    localStorage.setItem('qrlog.today.cols', '["name"]')
    show()
    fireEvent.click(card('Panelin görünüşü').getByRole('button', { name: 'Sıfırla' }))
    expect(localStorage.getItem('qrlog.today.cols')).toBeNull()
  })
})

describe('our support inside a customer’s company', () => {
  it('finds neither the notifications nor the PIN: they would be those of their own browser and account', () => {
    now.visit = { readOnly: false }
    show()
    expect(screen.queryByRole('region', { name: 'Bildirişlər' })).toBeNull()
    expect(screen.queryByRole('button', { name: 'PIN-i dəyiş' })).toBeNull()
    expect(card('Hesab').getByText(/Dəstək girişində/)).toBeTruthy()
    expect(now.getPreferences).not.toHaveBeenCalled()
  })
})

describe('the account', () => {
  it('names the role as the menu does, also for somebody today’s two roles do not describe', async () => {
    now.role = 'Employee'
    now.access = { panel: true, permissions: [], mode: 'Enforced', displayRole: 'employee', assignments: [{ roleName: 'Müşahidəçi', template: null }] } as unknown as MyAccess
    show()
    expect(card('Hesab').getByText('Müşahidəçi · Dalğa MMC')).toBeTruthy()
    await screen.findByText('İşçi gəldi')
  })
})

describe('the notifications', () => {
  const answerAsSaved = () => now.savePreferences.mockImplementation(async (input) => ({
    status: 200,
    data: {
      ...PREFS, updatedAtUtc: new Date().toISOString() + Math.random(), branchMode: input.branchMode, locationIds: input.locationIds,
      types: PREFS.types.map((type) => ({ ...type, enabled: input.enabledTypes.includes(type.key) })),
    },
  }))

  it('say that they are saved, until the next change, and leave no spare step for «back»', async () => {
    answerAsSaved()
    const goBack = vi.spyOn(window.history, 'back').mockImplementation(() => {})
    show()
    fireEvent.click(await screen.findByRole('switch', { name: /İşçi gecikdi/ }))
    fireEvent.click(screen.getByRole('button', { name: 'Yadda saxla' }))
    expect(await screen.findByText('Yadda saxlanıldı')).toBeTruthy()
    expect(goBack).toHaveBeenCalledOnce()
    fireEvent.click(screen.getByRole('switch', { name: /İşçi gecikdi/ }))
    expect(screen.queryByText('Yadda saxlanıldı')).toBeNull()
    goBack.mockRestore()
  })

  it('take all branches, or those found, with one press', async () => {
    show()
    fireEvent.click(await screen.findByRole('button', { name: 'Seçilənlər' }))
    fireEvent.click(screen.getByRole('button', { name: 'Hamısını seç' }))
    expect(screen.getByText('2 / 2 seçilib')).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'Təmizlə' }))
    expect(screen.getByText('0 / 2 seçilib')).toBeTruthy()
  })

  it('let an old choice of branches be corrected when only one branch is left', async () => {
    now.getPreferences.mockResolvedValue({ status: 200, data: { ...PREFS, companyWide: false, branchMode: 'selected', locationIds: [], branches: PREFS.branches.slice(0, 1) } })
    show()
    expect(await screen.findByRole('button', { name: 'Hamısı' })).toBeTruthy()
  })

  it('of this browser can be switched on again after the connection dropped', async () => {
    now.enablePush.mockRejectedValueOnce(new TypeError('network'))
    show()
    const turnOn = await screen.findByRole<HTMLButtonElement>('button', { name: 'Bildirişləri aç' })
    await act(async () => { fireEvent.click(turnOn) })
    expect(screen.getByText('Alınmadı. Bir azdan yenidən cəhd edin.')).toBeTruthy()
    expect(turnOn.disabled).toBe(false)
  })

  it('are saved as they were chosen', async () => {
    now.savePreferences.mockImplementation(async (input) => ({ status: 200, data: { ...PREFS, updatedAtUtc: '2026-12-31', locationIds: input.locationIds, branchMode: input.branchMode, types: PREFS.types.map((type) => ({ ...type, enabled: input.enabledTypes.includes(type.key) })) } }))
    show()
    const save = await screen.findByRole<HTMLButtonElement>('button', { name: 'Yadda saxla' })
    expect(save.disabled).toBe(true)
    fireEvent.click(screen.getByRole('switch', { name: /İşçi gecikdi/ }))
    fireEvent.click(screen.getByRole('button', { name: 'Seçilənlər' }))
    fireEvent.click(screen.getByRole('checkbox', { name: 'Xətai' }))
    fireEvent.click(save)
    await waitFor(() => expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Yadda saxla' }).disabled).toBe(true))
    expect(now.savePreferences).toHaveBeenCalledWith({ category: 'attendance', enabledTypes: ['checkin', 'late'], branchMode: 'selected', locationIds: ['b'], inApp: true, push: false, web: true })
  })

  it('keep what was chosen and say why when the server refuses or the connection drops', async () => {
    now.savePreferences.mockResolvedValueOnce({ status: 400, data: { error: 'NoChannel' } }).mockRejectedValueOnce(new TypeError('network'))
    show()
    fireEvent.click(await screen.findByRole('switch', { name: /İşçi gecikdi/ }))
    fireEvent.click(screen.getByRole('button', { name: 'Yadda saxla' }))
    expect((await screen.findByRole('alert')).textContent).toContain('ən azı bir kanal')
    fireEvent.click(screen.getByRole('button', { name: 'Yadda saxla' }))
    await waitFor(() => expect(screen.getByRole('alert').textContent).toContain('İnternet bağlantısını'))
    expect(screen.getByRole('switch', { name: /İşçi gecikdi/ }).getAttribute('aria-checked')).toBe('true')
  })

  it('can be asked for again when they did not load', async () => {
    now.getPreferences.mockRejectedValueOnce(new TypeError('network'))
    show()
    fireEvent.click(await screen.findByRole('button', { name: 'Yenidən yüklə' }))
    expect(await screen.findByText('İşçi gəldi')).toBeTruthy()
  })

  it('are only this browser’s for somebody who sees nobody’s attendance', async () => {
    now.getPreferences.mockResolvedValue({ status: 200, data: { ...PREFS, eligible: false } })
    show()
    expect(await screen.findByText('Bu cihazda bildirişlər söndürülüb')).toBeTruthy()
    expect(screen.queryByText('Davamiyyət bildirişləri')).toBeNull()
  })
})

describe('changing the PIN', () => {
  async function fill(current: string, next: string, repeated = next) {
    fireEvent.click(screen.getByRole('button', { name: 'PIN-i dəyiş' }))
    const dialog = within(screen.getByRole('dialog'))
    fireEvent.change(dialog.getByLabelText('Cari PIN'), { target: { value: current } })
    fireEvent.change(dialog.getByLabelText('Yeni PIN (4 rəqəm)'), { target: { value: next } })
    fireEvent.change(dialog.getByLabelText('Yeni PIN-i təkrarlayın'), { target: { value: repeated } })
    fireEvent.submit(screen.getByRole('dialog'))
  }

  it('keeps the person signed in with the token the server answers', async () => {
    now.changePassword.mockResolvedValue({ status: 200, data: { token: 'fresh' } })
    show()
    await fill('0001', '5839')
    await screen.findByText('PIN-iniz dəyişdirildi')
    expect(now.saveToken).toHaveBeenCalledWith('fresh')
    expect(screen.queryByRole('dialog')).toBeNull()
  })

  it('gives the focus back to its button', () => {
    show()
    const button = screen.getByRole('button', { name: 'PIN-i dəyiş' })
    button.focus()
    fireEvent.click(button)
    expect(document.activeElement).toBe(screen.getByLabelText('Cari PIN'))
    fireEvent.keyDown(document.activeElement!, { key: 'Escape' })
    expect(document.activeElement).toBe(button)
  })

  it('does not ask the server about two different PINs, and says how many tries are left', async () => {
    now.changePassword.mockResolvedValue({ status: 400, data: { error: 'InvalidCurrentPassword', remaining: 3 } })
    show()
    await fill('0001', '5839', '5830')
    expect(screen.getByRole('alert').textContent).toBe('Yeni PIN-lər uyğun gəlmir')
    expect(now.changePassword).not.toHaveBeenCalled()
    fireEvent.change(screen.getByLabelText('Yeni PIN-i təkrarlayın'), { target: { value: '5839' } })
    fireEvent.submit(screen.getByRole('dialog'))
    expect((await screen.findByRole('alert')).textContent).toBe('Cari PIN yanlışdır — 3 cəhdiniz qaldı')
    expect(now.saveToken).not.toHaveBeenCalled()
  })
})

describe('«Panelin görünüşü»', () => {
  const choose = (question: string, answer: string) => fireEvent.click(within(screen.getByRole('group', { name: question })).getByRole('button', { name: answer }))
  const chosen = (question: string) => within(screen.getByRole('group', { name: question })).getAllByRole('button').filter((button) => button.getAttribute('aria-pressed') === 'true').map((button) => button.textContent)

  it('starts light and in Azerbaijani, as the panel has always been', async () => {
    show()
    expect([chosen('Dil'), chosen('Rəng')]).toEqual([['Azərbaycanca'], ['İşıqlı']])
    await screen.findByText('İşçi gəldi')
  })

  it('keeps the language and the colour in this browser, and one choice does not undo the other', async () => {
    show()
    choose('Dil', 'Русский')
    choose('Rəng', 'Tünd')
    expect(readPanelPrefs()).toMatchObject({ lang: 'ru', theme: 'dark', narrow: false })
    expect([chosen('Dil'), chosen('Rəng')]).toEqual([['Русский'], ['Tünd']])
    await screen.findByText('İşçi gəldi')
  })

  it('goes back to the usual look when the browser holds a value nobody knows', async () => {
    localStorage.setItem('qrlog.panel', '{"theme":"pink","lang":"xx"}')
    show()
    expect([chosen('Dil'), chosen('Rəng')]).toEqual([['Azərbaycanca'], ['İşıqlı']])
    await screen.findByText('İşçi gəldi')
  })
})
