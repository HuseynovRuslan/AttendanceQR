// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { HourlyLeave } from '../api/hourlyLeave'
import { HourlyLeavePage } from './HourlyLeavePage'

/**
 * The employee's «Saatlıq icazə» screen, rendered: the form, what it refuses before sending, the request id that makes
 * a retried submit one request, and the list of one's own requests. Only the network is fake.
 */

const state = vi.hoisted(() => ({ enabled: true }))

vi.mock('../lib/companyFeatures', async (orig) => ({
  ...(await orig<typeof import('../lib/companyFeatures')>()),
  useCompanyFeature: () => state.enabled,
}))

const api = vi.hoisted(() => ({
  getMyHourlyLeaves: vi.fn(),
  requestHourlyLeave: vi.fn(),
  cancelHourlyLeave: vi.fn(),
}))
vi.mock('../api/hourlyLeave', () => api)
// Read once when the phone does not know the company's switches (lib/companyFeatureScreen) — never the real network.
const profile = vi.hoisted(() => ({
  getMyProfile: vi.fn(async (): Promise<{ status: number; data: { features: string[] } }> => ({ status: 200, data: { features: [] } })),
}))
vi.mock('../api/attendance', async (orig) => ({ ...(await orig<typeof import('../api/attendance')>()), getMyProfile: profile.getMyProfile }))

function leave(over: Partial<HourlyLeave> = {}): HourlyLeave {
  return {
    id: 'l1', employeeId: 'me', employeeName: 'Sınaq İşçi', locationName: 'Mərdəkan filialı', date: '2026-12-08',
    from: '12:00', to: '14:00', minutes: 120, isPaid: true, reason: 'Həkim qəbulu', status: 'Pending',
    createdAtUtc: '2026-12-07T08:00:00Z', requestedByName: null, decidedByName: null, decidedAtUtc: null,
    decisionNote: null, own: true, ...over,
  }
}

function renderPage() {
  return render(<MemoryRouter><HourlyLeavePage /></MemoryRouter>)
}

function fill(from: string, to: string, reason: string) {
  fireEvent.change(screen.getByLabelText('Başlanğıc'), { target: { value: from } })
  fireEvent.change(screen.getByLabelText('Bitmə'), { target: { value: to } })
  fireEvent.change(screen.getByLabelText('Səbəb'), { target: { value: reason } })
}

beforeEach(() => {
  state.enabled = true
  api.getMyHourlyLeaves.mockResolvedValue({ status: 200, data: [] })
  api.requestHourlyLeave.mockReset()
  api.cancelHourlyLeave.mockReset()
})

afterEach(() => {
  cleanup()
  vi.clearAllMocks()
})

describe('the hourly leave screen', () => {
  it('switched off: asks the profile once, then says so — no form, and the module is asked nothing', async () => {
    state.enabled = false
    renderPage()
    expect(screen.getByText('Yüklənir…')).toBeTruthy()
    expect(await screen.findByText('Saatlıq icazə şirkətiniz üçün aktiv deyil.')).toBeTruthy()
    expect(profile.getMyProfile).toHaveBeenCalledTimes(1)
    expect(screen.queryByText('Müraciət göndər')).toBeNull()
    expect(screen.queryByText('Müraciətlərim')).toBeNull()
    expect(api.getMyHourlyLeaves).not.toHaveBeenCalled()
  })

  it('switched off on the server while the screen was cached: the server’s word wins', async () => {
    api.getMyHourlyLeaves.mockResolvedValue({ status: 403, data: { error: 'FeatureDisabled', feature: 'hourly_leave' } })
    renderPage()
    expect(await screen.findByText('Saatlıq icazə şirkətiniz üçün aktiv deyil.')).toBeTruthy()
    expect(screen.queryByText('Müraciət göndər')).toBeNull()
    expect(screen.queryByText(/yüklənmədi/)).toBeNull()
  })

  it('works the duration out as the times are picked, across midnight too', async () => {
    renderPage()
    await screen.findByText('Hələ müraciətiniz yoxdur.')
    fill('12:00', '14:30', '')
    expect(screen.getByText('2 saat 30 dəq')).toBeTruthy()
    fill('23:00', '01:00', '')
    expect(screen.getByText('2 saat')).toBeTruthy()
  })

  it('refuses a too-short interval before sending anything', async () => {
    renderPage()
    await screen.findByText('Hələ müraciətiniz yoxdur.')
    fill('12:00', '12:10', 'Həkim')
    fireEvent.click(screen.getByText('Müraciət göndər'))
    expect(await screen.findByRole('alert')).toHaveProperty('textContent', 'İcazə ən azı 15 dəqiqə olmalıdır.')
    expect(api.requestHourlyLeave).not.toHaveBeenCalled()
  })

  it('sends the request, says what happens next, clears the form and reloads the list', async () => {
    api.requestHourlyLeave.mockResolvedValue({ status: 201, data: leave() })
    renderPage()
    await screen.findByText('Hələ müraciətiniz yoxdur.')
    api.getMyHourlyLeaves.mockResolvedValue({ status: 200, data: [leave()] })
    fill('12:00', '14:00', '  Həkim qəbulu  ')
    fireEvent.click(screen.getByText('Müraciət göndər'))
    expect(await screen.findByText(/Müraciət göndərildi/)).toBeTruthy()
    const body = api.requestHourlyLeave.mock.calls[0]![0]
    expect(body).toMatchObject({ from: '12:00', to: '14:00', reason: 'Həkim qəbulu' })
    expect(body.date).toMatch(/^\d{4}-\d{2}-\d{2}$/)
    expect(body.clientRequestId).toMatch(/^[0-9a-f-]{36}$/)
    expect((screen.getByLabelText('Səbəb') as HTMLTextAreaElement).value).toBe('')
    expect(await screen.findByText('Gözləyir')).toBeTruthy()
    expect(api.getMyHourlyLeaves).toHaveBeenCalledTimes(2)
  })

  it('a lost answer keeps the same request id, so pressing again cannot file it twice', async () => {
    api.requestHourlyLeave.mockRejectedValueOnce(new TypeError('Failed to fetch'))
    api.requestHourlyLeave.mockResolvedValueOnce({ status: 200, data: leave() })
    renderPage()
    await screen.findByText('Hələ müraciətiniz yoxdur.')
    fill('12:00', '14:00', 'Həkim qəbulu')
    fireEvent.click(screen.getByText('Müraciət göndər'))
    expect(await screen.findByText(/eyni müraciət ikinci dəfə yazılmayacaq/)).toBeTruthy()
    fireEvent.click(screen.getByText('Müraciət göndər'))
    expect(await screen.findByText(/Müraciət göndərildi/)).toBeTruthy()
    const [first, second] = api.requestHourlyLeave.mock.calls.map((c) => c[0].clientRequestId)
    expect(second).toBe(first)
  })

  it('a refusal is final: it is said in words and the next try is a new request', async () => {
    api.requestHourlyLeave.mockResolvedValueOnce({ status: 400, data: { error: 'Overlaps' } })
    api.requestHourlyLeave.mockResolvedValueOnce({ status: 400, data: { error: 'OutsideShift' } })
    renderPage()
    await screen.findByText('Hələ müraciətiniz yoxdur.')
    fill('12:00', '14:00', 'Həkim qəbulu')
    fireEvent.click(screen.getByText('Müraciət göndər'))
    expect(await screen.findByText('Bu saatlarda artıq başqa icazə var.')).toBeTruthy()
    fireEvent.click(screen.getByText('Müraciət göndər'))
    expect(await screen.findByText('Seçilən saatlar iş vaxtına düşmür.')).toBeTruthy()
    const [first, second] = api.requestHourlyLeave.mock.calls.map((c) => c[0].clientRequestId)
    expect(second).not.toBe(first)
  })

  it('without a connection it says so and does not offer to send', async () => {
    const online = vi.spyOn(navigator, 'onLine', 'get').mockReturnValue(false)
    try {
      renderPage()
      expect(screen.getByText(/İnternet yoxdur/)).toBeTruthy()
      expect((screen.getByText('Müraciət göndər') as HTMLButtonElement).disabled).toBe(true)
      online.mockReturnValue(true)
      act(() => { window.dispatchEvent(new Event('online')) })
      expect(screen.queryByText(/İnternet yoxdur/)).toBeNull()
    } finally {
      online.mockRestore()
    }
  })

  it('withdrawing takes a second tap, and only a pending request offers it', async () => {
    api.getMyHourlyLeaves.mockResolvedValue({
      status: 200,
      data: [leave(), leave({ id: 'l2', status: 'Approved', isPaid: false, decidedByName: 'Rəhbər', decisionNote: 'Oldu' })],
    })
    api.cancelHourlyLeave.mockResolvedValue({ status: 200, data: leave({ status: 'Cancelled' }) })
    renderPage()
    const withdraw = await screen.findAllByText('Geri götür')
    expect(withdraw).toHaveLength(1)
    expect(screen.getByText('2 saat · ödənişsiz')).toBeTruthy()
    expect(screen.getByText('Rəhbər (Rəhbər): Oldu')).toBeTruthy()
    fireEvent.click(withdraw[0]!)
    expect(api.cancelHourlyLeave).not.toHaveBeenCalled()
    fireEvent.click(screen.getByText('Təsdiq üçün yenidən toxunun'))
    await waitFor(() => expect(api.cancelHourlyLeave).toHaveBeenCalledWith('l1'))
  })

  it('a list that did not load says so and can be asked again', async () => {
    api.getMyHourlyLeaves.mockRejectedValueOnce(new TypeError('Failed to fetch'))
    renderPage()
    expect(await screen.findByText(/Müraciətlər yüklənmədi/)).toBeTruthy()
    fireEvent.click(screen.getByText('Yenidən cəhd et'))
    expect(await screen.findByText('Hələ müraciətiniz yoxdur.')).toBeTruthy()
  })
})
