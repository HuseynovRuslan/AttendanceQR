// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { EmploymentDatesChange } from '../../api/admin'
import { EmploymentDatesCard } from './EmploymentDatesCard'

/**
 * «Əmək müddəti» on a profile, the HR pass of 29.12.2026: the card is where the HR list's «Yoxdur» leads (…#employment)
 * and it opens with the hire date ready; its explanation is one line with the rest folded; its history is the newest
 * change first, in DD.MM.YYYY, with the rest one tap away; and while a change is being made it says whose dates they
 * are. The payroll side of the card is under payrollRound2. Only the network is fake.
 */

const api = vi.hoisted(() => ({ getEmploymentDatesHistory: vi.fn(), setEmploymentDates: vi.fn() }))
vi.mock('../../api/admin', async (orig) => ({
  ...(await orig<typeof import('../../api/admin')>()),
  getEmploymentDatesHistory: api.getEmploymentDatesHistory,
  setEmploymentDates: api.setEmploymentDates,
}))

const change = (over: Partial<EmploymentDatesChange>): EmploymentDatesChange => ({
  atUtc: '2026-12-29T08:00:00Z', byName: 'Admin Əliyev', bySupport: false,
  hireFrom: null, hireTo: '2024-03-01', terminationFrom: null, terminationTo: null, reason: 'Əmr №12',
  ...over,
})

function renderCard(over: Partial<Parameters<typeof EmploymentDatesCard>[0]> = {}) {
  return render(
    <EmploymentDatesCard
      employeeId="e1" hireDate={null} terminationDate={null} isActive canEdit onSaved={() => {}}
      fullName="Məmmədova Aysel" locationName="Baş ofis" {...over}
    />,
  )
}

beforeEach(() => {
  api.getEmploymentDatesHistory.mockResolvedValue({ status: 200, data: [] })
})

afterEach(() => {
  cleanup()
  vi.clearAllMocks()
  window.history.replaceState(null, '', '/')
})

describe('employment dates card (HR pass)', () => {
  it('is the place …#employment leads to, and opens there with the keyboard on the hire date', async () => {
    window.history.replaceState(null, '', '/admin/employees/e1#employment')
    const { container } = renderCard()
    expect(container.querySelector('#employment')).toBeTruthy()
    await waitFor(() => expect(document.activeElement).toBe(screen.getByLabelText('İşə qəbul tarixi')))
  })

  it('without the hash nothing is focused for you; read-only, nothing is focused either', async () => {
    renderCard()
    expect(document.activeElement).toBe(document.body)
    cleanup()
    window.history.replaceState(null, '', '/admin/employees/e1#employment')
    renderCard({ canEdit: false })
    expect(document.activeElement).toBe(document.body)
  })

  it('one line of explanation, the rest folded', () => {
    renderCard({ hireDate: '2024-03-01' })
    expect(screen.getByText('Maaş bu tarixlərə görə hesablanır. Hər dəyişiklik səbəbi ilə jurnala yazılır.')).toBeTruthy()
    const more = screen.getByText('Ətraflı').closest('details')!
    expect(more.open).toBe(false)
    expect(more.textContent).toMatch(/Tarix avtomatik təxmin edilmir/)
  })

  it('under each date picker, the date it holds in words — what is saved is still the picker’s own value', async () => {
    api.setEmploymentDates.mockResolvedValue({
      status: 200, data: { id: 'e1', hireDate: '2019-02-11', terminationDate: '2026-12-31' },
    })
    renderCard({ hireDate: '2019-02-11' })
    const hire = screen.getByLabelText('İşə qəbul tarixi') as HTMLInputElement
    const leave = screen.getByLabelText('İşdən çıxma tarixi (son iş günü)') as HTMLInputElement
    expect(hire.value).toBe('2019-02-11')
    // Read with the field: the line is its description, not loose text beside it.
    const said = screen.getByText('11 fevral 2019')
    expect(hire.getAttribute('aria-describedby')).toBe(said.id)
    // An empty picker has nothing under it.
    expect(leave.getAttribute('aria-describedby')).toBeNull()

    fireEvent.change(leave, { target: { value: '2026-12-31' } })
    expect(leave.getAttribute('aria-describedby')).toBe(screen.getByText('31 dekabr 2026').id)

    fireEvent.change(screen.getByLabelText('Dəyişikliyin səbəbi (məcburi)'), { target: { value: 'Əmr №40' } })
    fireEvent.click(screen.getByRole('button', { name: 'Yadda saxla' }))
    await waitFor(() => expect(api.setEmploymentDates).toHaveBeenCalledWith('e1', '2019-02-11', '2026-12-31', 'Əmr №40'))
  })

  it('a half-typed date says nothing rather than a guess', () => {
    renderCard({ hireDate: '2019-02-11' })
    const hire = screen.getByLabelText('İşə qəbul tarixi')
    // What a picker holds while its year is still being typed: no value at all.
    fireEvent.change(hire, { target: { value: '' } })
    expect(screen.queryByText(/fevral/)).toBeNull()
    expect(hire.getAttribute('aria-describedby')).toBeNull()
  })

  it('says whose dates they are while a change is being made', () => {
    renderCard()
    expect(screen.queryByText('Məmmədova Aysel')).toBeNull()
    fireEvent.change(screen.getByLabelText('İşə qəbul tarixi'), { target: { value: '2024-03-01' } })
    expect(screen.getByText('Məmmədova Aysel').closest('.hrp-form-who')!.textContent).toBe('Məmmədova AyselBaş ofis')
  })

  it('the history: the newest change first in DD.MM.YYYY HH:mm, the rest one tap away', async () => {
    api.getEmploymentDatesHistory.mockResolvedValue({
      status: 200,
      data: [
        change({ atUtc: '2026-12-01T06:30:00Z', reason: 'Köhnə' }),
        change({ atUtc: '2026-12-28T20:30:00Z', hireFrom: '2024-03-01', hireTo: '2024-03-04', reason: 'Əmr düzəlişi' }),
      ],
    })
    const { container } = renderCard({ hireDate: '2024-03-04' })
    await screen.findByText('Dəyişiklik tarixçəsi')
    const rows = () => [...container.querySelectorAll('.hrp-hist li')]
    expect(rows()).toHaveLength(1)
    // 20:30 UTC on the 28th is past midnight in Bakı — and the date is written out, not Chrome's «2026-12-29».
    expect(rows()[0].querySelector('.hrp-hist-m')!.textContent).toBe('29.12.2026 00:30 · Admin Əliyev')
    expect(rows()[0].textContent).toContain('İşə qəbul: 01.03.2024 → 04.03.2024')
    fireEvent.click(screen.getByRole('button', { name: 'Əvvəlki dəyişikliklər (1)' }))
    expect(rows()).toHaveLength(2)
    expect(rows()[1].querySelector('.hrp-hist-m')!.textContent).toBe('01.12.2026 10:30 · Admin Əliyev')
  })
})
