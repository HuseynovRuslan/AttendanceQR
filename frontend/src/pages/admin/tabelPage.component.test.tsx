// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { TabelPage } from './TabelPage'

/**
 * «Aylıq Tabel»: the grid is always the month named in the heading, a tabel or a file that did not come says so, and the
 * year box shows the year the arrows went to.
 */

type Answer = { status: number; data: unknown }

const net = vi.hoisted(() => ({
  answer: (() => Promise.resolve({ status: 404, data: null })) as (path: string) => Promise<Answer>,
}))

vi.mock('../../auth/AuthContext', () => ({
  useAuth: () => ({
    token: 't', isAuthenticated: true, role: 'Admin', employeeId: 'me', email: 'sinaq@test.local',
    mustChangePin: false, saveToken: () => {}, logout: () => {}, profiles: [], switchProfile: () => {},
  }),
}))
vi.mock('../../api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../api/client')>()),
  apiRequest: vi.fn((path: string) => net.answer(path)),
}))

const TABEL = '/api/reports/tabel?'

const tabelWith = (name: string) => ({
  year: 2026, month: 1, scopeLabel: '', daysInMonth: 1, legend: [],
  rows: [{
    employeeId: 'e1', employeeName: name, position: null, locationName: 'Ofis', days: ['İ'],
    workedDays: 1, absentDays: 0, leaveDays: 0, tripDays: 0, workedHours: 8,
  }],
})

const notFound = (): Promise<Answer> => Promise.resolve({ status: 404, data: null })
const renderPage = () => render(<MemoryRouter><TabelPage /></MemoryRouter>)
const yearBox = () => screen.getByRole('option', { name: String(new Date().getFullYear()) }).closest('select')!

beforeEach(() => { net.answer = notFound })
afterEach(() => { cleanup(); vi.unstubAllGlobals() })

describe('«Aylıq Tabel»', () => {
  it('drops the answer of a month that is no longer chosen', async () => {
    const waiting: ((name: string) => void)[] = []
    net.answer = (path) => path.startsWith(TABEL)
      ? new Promise((resolve) => waiting.push((name) => resolve({ status: 200, data: tabelWith(name) })))
      : notFound()
    renderPage()
    fireEvent.click(screen.getByRole('button', { name: 'Əvvəlki ay' }))
    fireEvent.click(screen.getByRole('button', { name: 'Əvvəlki ay' }))
    const [, previousMonth, monthBefore] = waiting

    monthBefore('Seçilmiş Ay')
    await screen.findByText('Seçilmiş Ay')
    previousMonth('Başqa Ay')
    await new Promise((resolve) => setTimeout(resolve, 0))

    expect(screen.queryByText('Başqa Ay')).toBeNull()
    expect(screen.getByText('Seçilmiş Ay')).toBeTruthy()
  })

  it('says that the tabel did not come', async () => {
    net.answer = () => Promise.resolve({ status: 500, data: null })
    renderPage()
    expect(await screen.findByText('Tabel yüklənmədi')).toBeTruthy()
  })

  it('does not wait for ever when the connection drops', async () => {
    net.answer = () => Promise.reject(new TypeError('Failed to fetch'))
    renderPage()
    expect(await screen.findByText('Tabel yüklənmədi')).toBeTruthy()
    expect(screen.queryByText('Yüklənir…')).toBeNull()
  })

  it('says that the Excel did not come', async () => {
    net.answer = (path) => (path.startsWith(TABEL) ? Promise.resolve({ status: 200, data: tabelWith('Bir İşçi') }) : notFound())
    vi.stubGlobal('fetch', vi.fn(async () => ({ ok: false, status: 500 })))
    renderPage()
    await screen.findByText('Bir İşçi')
    fireEvent.click(screen.getByRole('button', { name: 'Excel-ə çıxar' }))
    expect(await screen.findByText('Excel çıxarıla bilmədi')).toBeTruthy()
  })

  it('shows in the year box the year the arrows went to', () => {
    renderPage()
    const box = yearBox()
    for (let i = 0; i < 12; i++) fireEvent.click(screen.getByRole('button', { name: 'Növbəti ay' }))
    expect(box.value).toBe(String(new Date().getFullYear() + 1))
  })
})
