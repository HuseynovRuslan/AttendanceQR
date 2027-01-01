// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { PlanApply, PlanDay, PlanGrid } from '../../../api/shiftPlan'

/** The plan's windows and its grid while the page under them is still working: focus, Esc, and the days in the head. */

const api = vi.hoisted(() => ({
  getPlanLocations: vi.fn(),
  getShiftPlan: vi.fn(),
  applyShiftPlan: vi.fn(),
  getPlanChanges: vi.fn(),
  undoPlanChange: vi.fn(),
}))
vi.mock('../../../api/shiftPlan', () => api)

import { HistoryPanel } from './HistoryPanel'
import { PlanDrawer } from './PlanDrawer'
import { ShiftPlanner } from './ShiftPlanner'
import { addDays, datesOf, dayLabel } from './planModel'

const SHIFT = { id: 'd1', name: 'Səhər', start: '06:00', end: '15:00', overnight: false, locationId: null }
const PREVIEW = {
  status: 200,
  data: {
    preview: true, standing: false, people: 1, days: 1, newDays: 1, replacedDays: 0, clearedDays: 0, unchangedDays: 0, pastDays: 1,
    changes: [],
  },
}

function grid(from: string): PlanGrid {
  const dates = datesOf(from, addDays(from, 6))
  const day = (date: string): PlanDay => ({
    date, kind: 'base', scheduleId: 'd1', shift: 'Səhər', start: '06:00', end: '15:00', overnight: false, working: true,
    holiday: null, leave: null, checkIn: null, checkOut: null,
  })
  return {
    locationId: 'loc', from, to: dates[6], today: dates[2], schedules: [SHIFT],
    employees: [{ id: 'e1', name: 'Aysel Məmmədova', position: null, role: 'Employee', scheduleId: 'd1', days: dates.map(day) }],
  }
}

beforeEach(() => {
  api.getPlanLocations.mockResolvedValue({ status: 200, data: [{ id: 'loc', name: 'Filial A' }] })
  api.getShiftPlan.mockImplementation(async (_loc: string, from: string) => ({ status: 200, data: grid(from) }))
  api.getPlanChanges.mockResolvedValue({ status: 200, data: [] })
})
afterEach(() => { cleanup(); vi.clearAllMocks() })

const click = (el: Element) => act(async () => { fireEvent.click(el) })

describe('focus stays where the person is typing when the page behind redraws', () => {
  it('in «Yeni plan»', () => {
    // A new onClose on every draw, as the planner gives it.
    const drawer = () => (
      <PlanDrawer
        seed={{ employeeIds: ['e1'], from: '2026-12-28', to: '2026-12-28' }} employees={grid('2026-12-28').employees} shifts={[SHIFT]}
        today="2026-12-28" locationId="loc" saving={false} onClose={() => {}} onApply={async () => true}
      />
    )
    const { rerender } = render(drawer())
    const note = screen.getByPlaceholderText('məs. bayram həftəsi')
    note.focus()
    rerender(drawer())
    expect(document.activeElement).toBe(note)
  })

  it('in «Tarixçə»', async () => {
    api.getPlanChanges.mockResolvedValue({
      status: 200,
      data: [{ id: 'c1', at: '2026-11-12 14:32', by: 'Ruslan', summary: 'Gecə', people: 1, days: 1, isUndo: false, undoneAt: null, undoneBy: null, undoable: true, more: 0, items: [] }],
    })
    const panel = () => <HistoryPanel locationId="loc" reloadKey={0} busy={false} onClose={() => {}} onUndo={() => {}} />
    const { rerender } = render(panel())
    const undo = await screen.findByRole('button', { name: 'Geri al' })
    undo.focus()
    rerender(panel())
    expect(document.activeElement).toBe(undo)
  })
})

describe('Esc on «Keçmiş günlər dəyişəcək»', () => {
  it('closes only that question: the plan under it is still there', async () => {
    api.applyShiftPlan.mockImplementation(async (body: PlanApply) =>
      (body.preview ? PREVIEW : { status: 409, data: { error: 'PastDatesNeedConfirm', pastDays: 1 } }))
    render(<ShiftPlanner />)
    await screen.findByText('Aysel Məmmədova')
    await click(screen.getByRole('checkbox', { name: 'Aysel Məmmədova seç' }))
    await click(screen.getByRole('button', { name: 'Seçilənlərə plan yaz' }))
    await click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Davam et' }))
    await click(screen.getByRole('button', { name: 'Təsdiqlə və yadda saxla' }))
    const question = screen.getByRole('alertdialog', { name: 'Keçmiş günlər dəyişəcək' })

    await act(async () => { fireEvent.keyDown(within(question).getByRole('button', { name: 'Ləğv et' }), { key: 'Escape' }) })
    expect(screen.queryByRole('alertdialog')).toBeNull()
    expect(screen.queryByRole('dialog', { name: 'Planı yoxlayın' })).toBeTruthy()
  })
})

describe('the next week, while it is on its way', () => {
  it('the head keeps the days of the week that is still on screen', async () => {
    render(<ShiftPlanner />)
    await screen.findByText('Aysel Məmmədova')
    const shown = grid(api.getShiftPlan.mock.calls[0][1])
    const head = () => screen.getAllByRole('columnheader').map((th) => th.getAttribute('aria-label')).filter(Boolean)
    expect(head()).toEqual(datesOf(shown.from, shown.to).map(dayLabel))

    api.getShiftPlan.mockImplementation(() => new Promise(() => {}))
    await click(screen.getByRole('button', { name: 'Növbəti' }))
    expect(head()).toEqual(datesOf(shown.from, shown.to).map(dayLabel))
  })

  it('a plan that did not come because the connection dropped is said, with another try', async () => {
    api.getShiftPlan.mockRejectedValue(new TypeError('Failed to fetch'))
    render(<ShiftPlanner />)
    expect(await screen.findByText(/Plan yüklənmədi/)).toBeTruthy()
    expect(screen.getByRole('button', { name: 'Yenidən yüklə' })).toBeTruthy()
  })
})
