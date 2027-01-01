// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import type { ReactElement } from 'react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { DailyReportPage } from './DailyReportPage'
import { FieldVisitsAdminPage } from './FieldVisitsAdminPage'
import { GeofenceFitPage } from './GeofenceFitPage'
import { MissedCheckoutPage } from './MissedCheckoutPage'
import { OpenRecordsPage } from './OpenRecordsPage'
import { PayrollPage } from './PayrollPage'
import { ProblemsPage } from './ProblemsPage'
import { ReportsPage } from './ReportsPage'
import { SelfCorrectionsPage } from './SelfCorrectionsPage'
import { ShiftMismatchPage } from './ShiftMismatchPage'

/**
 * A connection that drops while a page asks for its data. The request throws then, and each of these pages used to stay
 * on «Yüklənir…» for good. It has to say that the data did not come, and be ready for another try.
 */

type Answer = { status: number; data: unknown }

const net = vi.hoisted(() => ({
  answer: (() => Promise.resolve({ status: 404, data: null })) as (path: string, method: string) => Promise<Answer>,
}))

vi.mock('../../auth/AuthContext', () => ({
  useAuth: () => ({
    token: 't', isAuthenticated: true, role: 'Admin', employeeId: 'me', email: 'sinaq@test.local',
    mustChangePin: false, saveToken: () => {}, logout: () => {}, profiles: [], switchProfile: () => {},
  }),
}))
vi.mock('../../api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../api/client')>()),
  apiRequest: vi.fn((path: string, options?: { method?: string }) => net.answer(path, options?.method ?? 'GET')),
}))

const noNetwork = (): Promise<Answer> => Promise.reject(new TypeError('Failed to fetch'))
const ok = (data: unknown): Promise<Answer> => Promise.resolve({ status: 200, data })
const show = (page: ReactElement) => render(<MemoryRouter>{page}</MemoryRouter>)

beforeEach(() => { net.answer = noNetwork })
afterEach(() => { cleanup(); vi.restoreAllMocks() })

describe('a page whose data did not come', () => {
  it.each<[string, ReactElement, string]>([
    ['Hesabatlar', <ReportsPage />, 'Hesabat yüklənmədi'],
    ['Əməkhaqqı', <PayrollPage />, 'Hesabat yüklənmədi'],
    ['Unudulmuş çıxış', <MissedCheckoutPage />, 'Siyahı yüklənmədi — səhifəni yeniləyin.'],
    ['Çıxışı unudulan günlər', <OpenRecordsPage />, 'Yüklənmədi'],
    ['Problemlər', <ProblemsPage />, 'Məlumat yüklənmədi'],
    ['Öz düzəlişləri', <SelfCorrectionsPage />, 'Siyahı yüklənmədi — səhifəni yeniləyin.'],
    ['Rəhbərlik hesabatı', <DailyReportPage />, 'Məlumat yüklənmədi. Səhifəni yeniləyin.'],
    ['Sahə ziyarətləri', <FieldVisitsAdminPage />, 'Yüklənmədi'],
    ['Növbə uyğunsuzluğu', <ShiftMismatchPage />, 'Məlumat alınmadı. Çıxıb yenidən girin.'],
    ['Radius uyğunsuzluğu', <GeofenceFitPage />, 'Məlumat alınmadı. Çıxıb yenidən girin.'],
  ])('«%s» says so and stops waiting', async (_name, page, message) => {
    show(page)
    expect(await screen.findByText(message)).toBeTruthy()
    expect(screen.queryByText('Yüklənir…')).toBeNull()
  })

  it('«Yüklə» can be pressed again when the connection is back', async () => {
    show(<PayrollPage />)
    await screen.findByText('Hesabat yüklənmədi')
    net.answer = () => ok({ from: '2026-11-01', to: '2026-11-30', scopeLabel: '', rows: [] })
    fireEvent.click(screen.getByRole('button', { name: 'Yüklə' }))
    await waitFor(() => expect(screen.queryByText('Hesabat yüklənmədi')).toBeNull())
  })
})

describe('«Unudulmuş çıxış» — a refusal is not an empty list', () => {
  it('does not say that nobody waits', async () => {
    net.answer = () => Promise.resolve({ status: 403, data: { error: 'Forbidden' } })
    show(<MissedCheckoutPage />)
    expect(await screen.findByText('Bu siyahıya icazəniz yoxdur — lazımdırsa, şirkətin adminindən xahiş edin.')).toBeTruthy()
    expect(screen.queryByText('Gözləyən tələb yoxdur ✓')).toBeNull()
  })

  it('still says that nobody waits when the list came empty', async () => {
    net.answer = () => ok([])
    show(<MissedCheckoutPage />)
    expect(await screen.findByText('Gözləyən tələb yoxdur ✓')).toBeTruthy()
  })
})

describe('a button whose request did not go through', () => {
  /** The reason dialog that every correction opens: the first ready reason, then its confirm button. */
  async function giveReason(confirmLabel: string) {
    const dialog = await screen.findByRole('dialog')
    fireEvent.click(dialog.querySelector('.acc-chip')!)
    const buttons = [...dialog.querySelectorAll('button')]
    fireEvent.click(buttons.find((b) => b.textContent === confirmLabel)!)
  }

  it('«Bağla» of an open day can be pressed again', async () => {
    net.answer = () => ok([{
      recordId: 'r1', employeeId: 'e1', employeeName: 'Bir İşçi', locationName: 'Ofis',
      attendanceDate: '2026-11-14', checkInAtUtc: '2026-11-14T06:00:00Z', closable: true,
    }])
    show(<OpenRecordsPage />)
    await screen.findByText('Bir İşçi')
    net.answer = noNetwork
    const button = () => screen.getByRole('button', { name: 'Bağla' }) as HTMLButtonElement
    fireEvent.click(button())
    await giveReason('Bağla')

    expect(await screen.findByText('Bağlanmadı')).toBeTruthy()
    expect(button().disabled).toBe(false)
  })

  it('«Önizləmə» closes its empty tab and gives the buttons back', async () => {
    net.answer = (path) => (path === '/api/admin/daily-report'
      ? ok({ canWholeCompany: true, botConfigured: true, botUsername: 'b', recipients: [], deliveries: [] })
      : ok([]))
    const tab = { close: vi.fn() }
    vi.spyOn(window, 'open').mockReturnValue(tab as unknown as Window)
    vi.spyOn(globalThis, 'fetch').mockRejectedValue(new TypeError('Failed to fetch'))
    show(<DailyReportPage />)
    const button = await screen.findByRole('button', { name: 'Önizləmə' }) as HTMLButtonElement
    fireEvent.click(button)

    expect(await screen.findByText('Önizləmə hazırlanmadı')).toBeTruthy()
    expect(tab.close).toHaveBeenCalled()
    expect(button.disabled).toBe(false)
  })
})
