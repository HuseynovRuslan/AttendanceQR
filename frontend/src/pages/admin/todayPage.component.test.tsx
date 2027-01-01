// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { TodayPage } from './TodayPage'

/**
 * «Davamiyyət», where the network is slow or refuses: the people on the board are always the chosen day's, a reason that
 * was not saved says so, and a failed Excel says so on the dialog the person is looking at.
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

const BOARD = '/api/reports/today'

const person = (over: Record<string, unknown> = {}) => ({
  employeeId: 'e1', employeeName: 'Bugünkü İşçi', locationId: 'l1', locationName: 'Ofis',
  status: 'OnTime', checkInAtUtc: '2026-11-14T05:00:00Z', checkOutAtUtc: '2026-11-14T14:00:00Z', ...over,
})

const ok = (data: unknown): Promise<Answer> => Promise.resolve({ status: 200, data })
const notFound = (): Promise<Answer> => Promise.resolve({ status: 404, data: null })
const noNetwork = (): Promise<Answer> => Promise.reject(new TypeError('Failed to fetch'))

const renderPage = () => render(<MemoryRouter><TodayPage /></MemoryRouter>)

beforeEach(() => { net.answer = notFound })
afterEach(() => { cleanup(); vi.unstubAllGlobals() })

describe('«Davamiyyət» — the people are the chosen day’s', () => {
  it('drops the answer of a day that is no longer chosen', async () => {
    const waiting: ((rows: unknown[]) => void)[] = []
    net.answer = (path) => path.startsWith(BOARD)
      ? new Promise((resolve) => waiting.push((rows) => resolve({ status: 200, data: rows })))
      : notFound()
    renderPage()
    fireEvent.click(screen.getByRole('button', { name: 'Əvvəlki gün' }))
    fireEvent.click(screen.getByRole('button', { name: 'Əvvəlki gün' }))
    const [, yesterday, dayBefore] = waiting

    dayBefore([person({ employeeName: 'Srağagünkü İşçi' })])
    await screen.findByText('Srağagünkü İşçi')
    yesterday([person({ employeeName: 'Dünənki İşçi' })])
    await new Promise((resolve) => setTimeout(resolve, 0))

    expect(screen.queryByText('Dünənki İşçi')).toBeNull()
    expect(screen.getByText('Srağagünkü İşçi')).toBeTruthy()
  })

  it('does not leave the old day’s people under a day that never loaded', async () => {
    net.answer = (path) => (path.startsWith(BOARD) ? ok([person()]) : notFound())
    renderPage()
    await screen.findByText('Bugünkü İşçi')

    net.answer = noNetwork
    fireEvent.click(screen.getByRole('button', { name: 'Əvvəlki gün' }))

    expect(await screen.findByText('Məlumat yüklənmədi')).toBeTruthy()
    expect(screen.queryByText('Bugünkü İşçi')).toBeNull()
  })
})

describe('«Davamiyyət» — a reason that was not saved', () => {
  const onLeave = person({ status: 'OnLeave', leaveType: 'Vacation', leaveId: 'L1', checkInAtUtc: null, checkOutAtUtc: null })

  async function openReasonMenu() {
    renderPage()
    await screen.findByText('Bugünkü İşçi')
    fireEvent.click(screen.getByTitle('Səbəb təyin et / dəyiş'))
  }

  /** The board answers; of the two leave calls the delete goes through and the add does what the test says. */
  function answerWith(add: () => Promise<Answer>) {
    const boards: string[] = []
    net.answer = (path, method) => {
      if (path.startsWith(BOARD)) { boards.push(path); return ok([onLeave]) }
      if (method === 'DELETE') return ok({ deleted: 'L1' })
      if (method === 'POST') return add()
      return notFound()
    }
    return boards
  }

  it('says so when the server refuses, and reads the board again: the old reason is already gone', async () => {
    const boards = answerWith(() => Promise.resolve({ status: 409, data: { error: 'AllOverlap' } }))
    await openReasonMenu()
    const before = boards.length
    fireEvent.click(screen.getByRole('button', { name: 'Xəstəlik' }))

    expect(await screen.findByText('Səbəb yazılmadı — yenidən cəhd edin')).toBeTruthy()
    await waitFor(() => expect(boards.length).toBe(before + 1))
  })

  it('says so when the connection drops in between', async () => {
    const boards = answerWith(noNetwork)
    await openReasonMenu()
    const before = boards.length
    fireEvent.click(screen.getByRole('button', { name: 'Xəstəlik' }))

    expect(await screen.findByText('Səbəb yazılmadı — yenidən cəhd edin')).toBeTruthy()
    await waitFor(() => expect(boards.length).toBe(before + 1))
  })

  it('says so when a reason could not be taken off', async () => {
    net.answer = (path, method) => {
      if (path.startsWith(BOARD)) return ok([onLeave])
      return method === 'DELETE' ? Promise.resolve({ status: 403, data: { error: 'Forbidden' } }) : notFound()
    }
    await openReasonMenu()
    fireEvent.click(screen.getByRole('button', { name: 'Səbəbi sil' }))

    expect(await screen.findByText('Səbəb silinmədi — yenidən cəhd edin')).toBeTruthy()
  })
})

describe('«Davamiyyət» — the reason menu near the bottom of the window', () => {
  it('stands high enough for its last line', async () => {
    net.answer = (path) => (path.startsWith(BOARD) ? ok([person({ status: 'DayOff', checkInAtUtc: null })]) : notFound())
    renderPage()
    await screen.findByText('Bugünkü İşçi')
    const pencil = screen.getByTitle('Səbəb təyin et / dəyiş')
    pencil.getBoundingClientRect = () => ({ bottom: window.innerHeight - 20, left: 40 }) as DOMRect
    fireEvent.click(pencil)

    const menu = screen.getByText('Qayıb yaz').closest('.reason-pop') as HTMLElement
    // Seven lines of 36 px, the heading and the frame.
    expect(parseInt(menu.style.top, 10)).toBeLessThanOrEqual(window.innerHeight - 294)
  })
})

describe('«Davamiyyət» — an Excel that failed', () => {
  it('says so on the dialog, not on the page behind it', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => ({ ok: false, status: 500 })))
    net.answer = (path) => (path.startsWith(BOARD) ? ok([person()]) : notFound())
    renderPage()
    await screen.findByText('Bugünkü İşçi')
    fireEvent.click(screen.getByRole('button', { name: 'Excel-ə çıxar' }))
    const exportButton = screen.getByRole('button', { name: 'Çıxar' })
    fireEvent.click(exportButton)

    const message = await screen.findByText('Excel çıxarıla bilmədi')
    expect(exportButton.closest('.card')!.contains(message)).toBe(true)
  })
})
