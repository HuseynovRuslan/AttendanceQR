// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { FieldVisitsAdminPage } from './FieldVisitsAdminPage'

/**
 * «Sahə ziyarətləri»: the visits on the board are the chosen day's, a second task does not go out without its place, and
 * what a button of the visit card could not do is said on that card.
 */

type Answer = { status: number; data: unknown }

const net = vi.hoisted(() => ({
  answer: (() => Promise.resolve({ status: 404, data: null })) as (path: string, method: string, body: unknown) => Promise<Answer>,
}))

vi.mock('../../auth/AuthContext', () => ({
  useAuth: () => ({
    token: 't', isAuthenticated: true, role: 'Admin', employeeId: 'me', email: 'sinaq@test.local',
    mustChangePin: false, saveToken: () => {}, logout: () => {}, profiles: [], switchProfile: () => {},
  }),
}))
vi.mock('../../api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../api/client')>()),
  apiRequest: vi.fn((path: string, options?: { method?: string; body?: unknown }) =>
    net.answer(path, options?.method ?? 'GET', options?.body)),
}))
vi.mock('../../components/LocationMapPicker', () => ({ LocationMapPicker: () => <div>xəritə</div> }))

const BOARD = '/api/field-visits'
const isBoard = (path: string) => path === BOARD || path.startsWith(`${BOARD}?`)

const visit = (over: Record<string, unknown> = {}) => ({
  id: 'v1', employeeId: 'e1', employeeName: 'Bugünkü İşçi', phone: null, locationId: 'l1', locationName: 'Ofis',
  assignedByName: null, selfReported: true, status: 'CheckedIn', targetLabel: 'Park',
  targetLatitude: null, targetLongitude: null, targetRadiusMeters: null,
  checkInAtUtc: '2026-11-14T05:00:00Z', checkInLatitude: null, checkInLongitude: null, checkInDistanceMeters: null,
  checkOutAtUtc: null, checkOutLatitude: null, checkOutLongitude: null, durationMinutes: null,
  hasCheckInPhoto: false, hasCheckOutPhoto: false, hasWorkPhoto: false, checklistTotal: 0, checklistDone: 0, note: null, ...over,
})

const ok = (data: unknown): Promise<Answer> => Promise.resolve({ status: 200, data })
const notFound = (): Promise<Answer> => Promise.resolve({ status: 404, data: null })

const renderPage = () => render(<MemoryRouter><FieldVisitsAdminPage /></MemoryRouter>)

beforeEach(() => { net.answer = notFound })
afterEach(() => { cleanup(); vi.useRealTimers(); vi.restoreAllMocks() })

describe('«Sahə ziyarətləri» — the visits are the chosen day’s', () => {
  it('drops today’s quiet refresh when it lands after yesterday was chosen', async () => {
    vi.useFakeTimers()
    const waiting: ((rows: unknown[]) => void)[] = []
    net.answer = (path) => isBoard(path)
      ? new Promise((resolve) => waiting.push((rows) => resolve({ status: 200, data: rows })))
      : notFound()
    renderPage()
    await act(async () => waiting[0]([visit()]))
    await act(async () => { vi.advanceTimersByTime(30_000) })
    fireEvent.click(screen.getByRole('button', { name: 'Əvvəlki gün' }))
    const [, refreshOfToday, yesterday] = waiting

    await act(async () => yesterday([visit({ id: 'v2', employeeName: 'Dünənki İşçi' })]))
    await act(async () => refreshOfToday([visit()]))

    expect(screen.getByText('Dünənki İşçi')).toBeTruthy()
    expect(screen.queryByText('Bugünkü İşçi')).toBeNull()
  })
})

describe('«Sahə ziyarətləri» — a day without visits', () => {
  const EMPTY_DAY = 'Bu gün üçün sahə ziyarəti yoxdur'

  it('is not said of a day that did not load', async () => {
    net.answer = () => Promise.resolve({ status: 500, data: null })
    renderPage()
    expect(await screen.findByText('Yüklənmədi')).toBeTruthy()
    expect(screen.queryByText(EMPTY_DAY)).toBeNull()
  })

  it('stays on the page when the form was sent without a worker', async () => {
    net.answer = (path) => (isBoard(path) ? ok([]) : notFound())
    renderPage()
    await screen.findByText(EMPTY_DAY)
    fireEvent.click(screen.getByRole('button', { name: '+ Yeni tapşırıq' }))
    fireEvent.click(screen.getByRole('button', { name: 'Tapşır' }))
    expect(screen.getByText('İşçi seçin')).toBeTruthy()
    expect(screen.getByText(EMPTY_DAY)).toBeTruthy()
  })
})

describe('«Sahə ziyarətləri» — two tasks one after another', () => {
  it('forgets the branch together with its name and its point', async () => {
    const sent: unknown[] = []
    net.answer = (path, method, body) => {
      if (method === 'POST') { sent.push(body); return ok({ id: 'new' }) }
      if (isBoard(path)) return ok([])
      if (path === `${BOARD}/assignable`) return ok([{ id: 'e1', fullName: 'Sahə İşçisi', location: null }])
      if (path === '/api/admin/locations')
        return ok([{ id: 'l1', name: 'Dədə Qorqud Parkı', latitude: 40.4, longitude: 49.8, radiusMeters: 150, isActive: true }])
      return notFound()
    }
    renderPage()
    fireEvent.click(screen.getByRole('button', { name: '+ Yeni tapşırıq' }))
    const branch = (await screen.findByRole('option', { name: 'Dədə Qorqud Parkı' })).closest('select')!
    const worker = (await screen.findByRole('option', { name: 'Sahə İşçisi' })).closest('select')!
    fireEvent.change(worker, { target: { value: 'e1' } })
    fireEvent.change(branch, { target: { value: 'l1' } })
    fireEvent.click(screen.getByRole('button', { name: 'Tapşır' }))
    await waitFor(() => expect(sent).toHaveLength(1))

    fireEvent.click(await screen.findByRole('button', { name: '+ Yeni tapşırıq' }))
    const branchAgain = screen.getByRole('option', { name: 'Dədə Qorqud Parkı' }).closest('select')!
    expect(branchAgain.value).toBe('')
    expect(screen.queryByText('Obyektin koordinatı və radiusu avtomatik götürüldü.')).toBeNull()
  })
})

describe('«Sahə ziyarətləri» — the visit card', () => {
  /** Yesterday's open visit, its card opened: only there is «Çıxışı bağla» offered. */
  async function openCard() {
    net.answer = (path) => (isBoard(path) ? ok([visit()]) : notFound())
    renderPage()
    await screen.findByText('Bugünkü İşçi')
    fireEvent.click(screen.getByRole('button', { name: 'Əvvəlki gün' }))
    fireEvent.click(await screen.findByRole('button', { name: 'Təfərrüat' }))
    return screen.getByRole('button', { name: 'Bağla' }).closest('.card') as HTMLElement
  }

  it('says on itself that the time was typed wrong', async () => {
    window.prompt = () => 'saat altıda'
    const card = await openCard()
    fireEvent.click(within(card).getByRole('button', { name: 'Çıxışı bağla' }))

    expect(within(card).getByText('Vaxt formatı: GG.AA.İİİİ SS:DD')).toBeTruthy()
  })

  it('says on itself that the connection dropped', async () => {
    window.prompt = () => ''
    const card = await openCard()
    net.answer = () => Promise.reject(new TypeError('Failed to fetch'))
    fireEvent.click(within(card).getByRole('button', { name: 'Çıxışı bağla' }))

    expect(await within(card).findByText('Bağlanmadı')).toBeTruthy()
  })

  it('closes on Escape', async () => {
    const card = await openCard()
    fireEvent.keyDown(window, { key: 'Escape' })
    expect(card.isConnected).toBe(false)
  })
})
