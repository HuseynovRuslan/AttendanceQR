// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { useState } from 'react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { DateRangePicker } from '../../components/DateRangePicker'
import { useEscape } from '../../lib/useEscape'
import { net, OK, resetNetwork } from './fakeNetwork'
import { TodayPage } from './TodayPage'
import { useListEscape } from './useListEscape'
import { useModal } from './useModal'

/** Escape closes what is open on top, and only that: a list first, the window around it with the next press. */

vi.mock('../../auth/AuthContext', () => ({
  useAuth: () => ({
    token: 't', isAuthenticated: true, role: 'Admin', employeeId: 'me', email: 'sinaq@test.local',
    mustChangePin: false, saveToken: () => {}, logout: () => {}, profiles: [], switchProfile: () => {},
  }),
}))
vi.mock('../../api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../api/client')>()),
  apiRequest: (await import('./fakeNetwork')).fakeApiRequest,
}))

beforeEach(() => {
  net.routes['GET /api/reports/today'] = OK([{
    employeeId: 'e1', employeeName: 'Bir İşçi', locationId: 'l1', locationName: 'Ofis', status: 'OnTime',
    checkInAtUtc: '2026-11-14T05:00:00Z', checkOutAtUtc: '2026-11-14T14:00:00Z',
  }])
})
afterEach(() => { cleanup(); resetNetwork() })

const pressEscape = () => fireEvent.keyDown(document.body, { key: 'Escape' })

describe('Escape closes a pop-up', () => {
  it('the Excel window of «Davamiyyət»', async () => {
    render(<MemoryRouter><TodayPage /></MemoryRouter>)
    await screen.findAllByText('Bir İşçi')
    fireEvent.click(screen.getByRole('button', { name: 'Excel-ə çıxar' }))
    expect(screen.getByRole('dialog', { name: 'Excel-ə çıxar' })).toBeTruthy()
    pressEscape()
    expect(screen.queryByRole('dialog')).toBeNull()
  })

  it('the list of columns', async () => {
    render(<MemoryRouter><TodayPage /></MemoryRouter>)
    await screen.findAllByText('Bir İşçi')
    const button = screen.getByRole('button', { name: /Sütun/ })
    fireEvent.click(button)
    expect(button.getAttribute('aria-expanded')).toBe('true')
    pressEscape()
    expect(button.getAttribute('aria-expanded')).toBe('false')
  })

  it('the choice of dates', () => {
    render(<DateRangePicker from="2026-12-01" to="2026-12-01" onApply={() => {}} />)
    fireEvent.click(screen.getByRole('button', { name: /01\.12\.2026/ }))
    expect(screen.getByRole('button', { name: 'Keçən ay' })).toBeTruthy()
    pressEscape()
    expect(screen.queryByRole('button', { name: 'Keçən ay' })).toBeNull()
  })
})

function WindowWithList() {
  const [isOpen, setIsOpen] = useState(true)
  useListEscape()
  useEscape(isOpen, () => setIsOpen(false))
  return isOpen ? <div role="dialog"><select aria-label="Növbə"><option>Səhər</option></select></div> : null
}

describe('Escape in an open list', () => {
  it('leaves the window around it open: what is typed there stays', () => {
    render(<WindowWithList />)
    // An open list drawn by the page has the focus on one of its lines.
    fireEvent.keyDown(screen.getByRole('option', { name: 'Səhər' }), { key: 'Escape' })
    expect(screen.getByRole('dialog')).toBeTruthy()
    fireEvent.keyDown(screen.getByRole('combobox', { name: 'Növbə' }), { key: 'Escape' })
    expect(screen.queryByRole('dialog')).toBeNull()
  })
})

function TestWindow({ name, onClose }: { name: string; onClose: () => void }) {
  return <div ref={useModal<HTMLDivElement>(onClose)} tabIndex={-1} role="dialog" aria-label={name}><button>{name}</button></div>
}

describe('a question over an open drawer', () => {
  it('has the keyboard alone: Escape closes it and not the drawer', () => {
    const closeDrawer = vi.fn()
    const closeQuestion = vi.fn()
    const both = (isAsking: boolean) => <><TestWindow name="Kömək" onClose={closeDrawer} />{isAsking && <TestWindow name="Sual" onClose={closeQuestion} />}</>
    const { rerender } = render(both(false))
    rerender(both(true))
    pressEscape()
    expect(closeQuestion).toHaveBeenCalledOnce()
    expect(closeDrawer).not.toHaveBeenCalled()
    rerender(both(false))
    pressEscape()
    expect(closeDrawer).toHaveBeenCalledOnce()
  })
})
