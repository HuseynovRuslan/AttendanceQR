// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { HrCard, HrHistoryItem, PriorService } from '../../api/hr'
import { HrProfileCard } from './HrProfileCard'

/**
 * «HR məlumatları» on a profile (HR Faza 1A), rendered: what the dates add up to and nothing made up when they are
 * missing, zero told apart from unknown, one's own card read-only, a change that needs a reason and carries the version
 * it was read at, a card saved by somebody else in the meantime shown before anything is overwritten, and the history.
 * Only the network is fake.
 */

const api = vi.hoisted(() => ({ getHrCard: vi.fn(), getHrHistory: vi.fn(), setPriorService: vi.fn() }))
vi.mock('../../api/hr', async (orig) => ({
  ...(await orig<typeof import('../../api/hr')>()),
  getHrCard: api.getHrCard,
  getHrHistory: api.getHrHistory,
  setPriorService: api.setPriorService,
}))

function card(over: Partial<HrCard> = {}): HrCard {
  return {
    employeeId: 'e1', tracked: true, panelOnly: false, isActive: true, isSelf: false, canEdit: true,
    state: 'Working', timeAtCompany: { years: 5, months: 9, days: 15 },
    workYear: { number: 6, start: '2026-03-15', end: '2027-03-14', endsAtTermination: false },
    priorService: null, confirmedByName: null, confirmedAtUtc: null, gaps: ['PriorService'], version: 1, asOf: '2026-12-29',
    ...over,
  }
}

const ok = <T,>(data: T) => ({ status: 200, data })
const EMAS: PriorService = { years: 3, months: 2, days: 10, source: 'Emas' }

function renderCard(over: {
  hireDate?: string | null
  terminationDate?: string | null
  fullName?: string
  position?: string | null
  locationName?: string | null
} = {}) {
  return render(
    <HrProfileCard
      employeeId="e1"
      hireDate={over.hireDate ?? '2021-03-15'}
      terminationDate={over.terminationDate ?? null}
      fullName={over.fullName}
      position={over.position}
      locationName={over.locationName}
    />,
  )
}

/** The three tiles' values, left to right. */
const tileValues = (container: HTMLElement) => [...container.querySelectorAll('.hrp-tile-v')].map((v) => v.textContent)

const type = (label: string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } })

beforeEach(() => {
  api.getHrCard.mockResolvedValue(ok(card()))
  api.getHrHistory.mockResolvedValue(ok([]))
})

afterEach(() => {
  cleanup()
  vi.clearAllMocks()
})

describe('what the card says', () => {
  it('the time at the company and the work year from the dates, and prior service not known said as such', async () => {
    const { container } = renderCard()
    expect(await screen.findByText('5 il 9 ay 15 gün')).toBeTruthy()
    expect(screen.getByText('6-cı il')).toBeTruthy()
    expect(screen.getByText('15.03.2026 – 14.03.2027')).toBeTruthy()
    expect(tileValues(container)).toEqual(['5 il 9 ay 15 gün', '6-cı il', 'Məlum deyil'])
    expect(screen.getByText('Məlum deyil').closest('.hrp-tile')!.className).toContain('is-warn')
    expect(screen.getByText('29.12.2026 tarixinə')).toBeTruthy()
    // The two lengths are never added up, and the calendar time is not the leave's service — said under
    // «Necə hesablanır?», folded, rather than as a paragraph read on every visit.
    expect(screen.getByText(/toplanmır/).textContent).toMatch(/məzuniyyət hüququ verən staj deyil/)
    expect(screen.getByText(/toplanmır/).closest('details')!.open).toBe(false)
    expect(screen.getByText('Necə hesablanır?')).toBeTruthy()
    expect(screen.getByRole('button', { name: 'Əvvəlki stajı daxil et' })).toBeTruthy()
  })

  it('zero is not unknown: «Yoxdur», with its document and who confirmed it when', async () => {
    api.getHrCard.mockResolvedValue(ok(card({
      priorService: { years: 0, months: 0, days: 0, source: 'WorkBook' },
      confirmedByName: 'Admin Əliyev', confirmedAtUtc: '2026-12-28T20:30:00Z', gaps: [],
    })))
    const { container } = renderCard()
    await screen.findByText('Yoxdur')
    expect(tileValues(container)[2]).toBe('Yoxdur')
    expect(screen.getByText('Yoxdur').closest('.hrp-tile')!.className).not.toContain('is-warn')
    expect(screen.getByText(/Əmək kitabçası/)).toBeTruthy()
    // 20:30 UTC on the 28th is past midnight in Baku.
    expect(screen.getByText('Təsdiqlədi: Admin Əliyev, 29.12.2026')).toBeTruthy()
  })

  it('a person who left: the last work year, and the time stopped on the leaving date', async () => {
    api.getHrCard.mockResolvedValue(ok(card({
      state: 'Left', timeAtCompany: { years: 5, months: 6, days: 0 },
      workYear: { number: 6, start: '2025-01-01', end: '2025-06-30', endsAtTermination: true },
    })))
    renderCard({ hireDate: '2020-01-01', terminationDate: '2025-06-30' })
    expect(await screen.findByText('5 il 6 ay')).toBeTruthy()
    expect(screen.getByText('İşdən çıxma tarixində dayanıb')).toBeTruthy()
    expect(screen.getByText('Son iş ili')).toBeTruthy()
    expect(screen.getByText('01.01.2025 – 30.06.2025')).toBeTruthy()
  })

  it('no hire date: nothing is computed and nothing made up', async () => {
    api.getHrCard.mockResolvedValue(ok(card({
      state: 'NoHireDate', timeAtCompany: null, workYear: null, gaps: ['HireDate', 'PriorService'],
    })))
    const { container } = renderCard({ hireDate: null })
    expect(await screen.findByText('İşə qəbul tarixi yoxdur')).toBeTruthy()
    expect(tileValues(container)).toEqual(['—', '—', 'Məlum deyil'])
    expect(screen.getByText('Hesablanmır')).toBeTruthy()
    // Not a second amber warning: «Əmək müddəti» right above already says it, next to the field that fixes it.
    expect(screen.getByText('İşə qəbul tarixi yoxdur').closest('.hrp-tile')!.className).not.toContain('is-warn')
  })

  it('dates that contradict each other are this card’s own warning', async () => {
    api.getHrCard.mockResolvedValue(ok(card({
      state: 'DatesInconsistent', timeAtCompany: null, workYear: null, gaps: ['Dates', 'PriorService'],
    })))
    renderCard({ hireDate: '2025-06-01', terminationDate: '2025-01-31' })
    const note = await screen.findByText(/tarixləri yoxlayın/)
    expect(note.closest('.hrp-tile')!.className).toContain('is-warn')
  })

  it('a switched-off module: the card is not there at all', async () => {
    api.getHrCard.mockResolvedValue({ status: 403, data: { error: 'FeatureDisabled', feature: 'hr_leave' } })
    const { container } = renderCard()
    await waitFor(() => expect(container.firstChild).toBeNull())
  })

  it('a failed load is said, with a way to try again', async () => {
    api.getHrCard.mockResolvedValueOnce({ status: 500, data: null })
    renderCard()
    expect((await screen.findByRole('alert')).textContent).toMatch(/HR məlumatları yüklənmədi/)
    fireEvent.click(screen.getByRole('button', { name: 'Yenidən yüklə' }))
    expect(await screen.findByText('5 il 9 ay 15 gün')).toBeTruthy()
  })

  it('a panel-only account is not HR’s: no figures, no form', async () => {
    api.getHrCard.mockResolvedValue(ok(card({
      tracked: false, panelOnly: true, canEdit: false, state: null, timeAtCompany: null, workYear: null, gaps: [],
    })))
    const { container } = renderCard()
    expect(await screen.findByText(/yalnız panel üçündür və HR uçotuna düşmür/)).toBeTruthy()
    expect(container.querySelector('.hrp-tile')).toBeNull()
    expect(screen.queryByRole('button', { name: /Əvvəlki stajı/ })).toBeNull()
  })

  it('one’s own card is read, never offered to change', async () => {
    api.getHrCard.mockResolvedValue(ok(card({ isSelf: true, canEdit: false })))
    renderCard()
    expect(await screen.findByText(/Öz HR məlumatlarınızı dəyişə bilməzsiniz/)).toBeTruthy()
    expect(screen.queryByRole('button', { name: /Əvvəlki stajı/ })).toBeNull()
  })

  it('a change of the dates above reloads it', async () => {
    const view = renderCard()
    await screen.findByText('5 il 9 ay 15 gün')
    expect(api.getHrCard).toHaveBeenCalledTimes(1)
    view.rerender(<HrProfileCard employeeId="e1" hireDate="2021-03-16" terminationDate={null} />)
    await waitFor(() => expect(api.getHrCard).toHaveBeenCalledTimes(2))
  })
})

describe('entering prior service', () => {
  async function openForm(name = 'Əvvəlki stajı daxil et') {
    fireEvent.click(await screen.findByRole('button', { name }))
  }

  it('the form says whose record it is, and the keyboard lands on its first field and back on the button', async () => {
    renderCard({ fullName: 'Məmmədova Aysel', position: 'Mühasib', locationName: 'Baş ofis' })
    await openForm()
    const form = screen.getByRole('group', { name: 'Əvvəlki iş stajını daxil et' })
    expect(form.querySelector('.hrp-form-who')!.textContent).toBe('Məmmədova AyselMühasib · Baş ofis')
    expect(document.activeElement).toBe(screen.getByLabelText('İl'))

    fireEvent.click(screen.getByRole('button', { name: 'Ləğv et' }))
    expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Əvvəlki stajı daxil et' }))
  })

  it('asks for a reason, then saves the figures with the version the card was read at', async () => {
    api.setPriorService.mockResolvedValue(ok(card({
      priorService: EMAS, version: 2, confirmedByName: 'Admin Əliyev', confirmedAtUtc: '2026-12-29T08:00:00Z', gaps: [],
    })))
    renderCard()
    await openForm()
    type('İl', '3')
    type('Ay', '2')
    type('Gün', '10')
    fireEvent.click(screen.getByRole('button', { name: 'ƏMAS çıxarışı' }))
    expect(screen.getByRole('button', { name: 'ƏMAS çıxarışı' }).getAttribute('aria-pressed')).toBe('true')

    fireEvent.click(screen.getByRole('button', { name: 'Yadda saxla' }))
    expect(screen.getByRole('alert').textContent).toBe('Dəyişikliyin səbəbini yazın — hər dəyişiklik jurnala yazılır')
    expect(screen.getByLabelText('Dəyişikliyin səbəbi (məcburi)').getAttribute('aria-invalid')).toBe('true')
    expect(api.setPriorService).not.toHaveBeenCalled()

    type('Dəyişikliyin səbəbi (məcburi)', '  ƏMAS çıxarışı yoxlanıldı  ')
    expect(screen.getByText('28/300')).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'Yadda saxla' }))
    await screen.findByText('Yadda saxlanıldı və jurnala yazıldı')
    expect(api.setPriorService).toHaveBeenCalledWith('e1', EMAS, 'ƏMAS çıxarışı yoxlanıldı', 1)
    expect(screen.getByText('3 il 2 ay 10 gün')).toBeTruthy()
    expect(screen.getByRole('button', { name: 'Əvvəlki stajı dəyiş' })).toBeTruthy()
    // The history is read again, so the change just made is on it.
    expect(api.getHrHistory).toHaveBeenCalledTimes(2)
  })

  it('«Əvvəlki iş stajı yoxdur» sends a zero with its document — not an empty value', async () => {
    api.setPriorService.mockResolvedValue(ok(card({ priorService: { years: 0, months: 0, days: 0, source: 'WorkBook' }, version: 2 })))
    renderCard()
    await openForm()
    fireEvent.click(screen.getByLabelText('Əvvəlki iş stajı yoxdur'))
    expect((screen.getByLabelText('İl') as HTMLInputElement).disabled).toBe(true)
    fireEvent.click(screen.getByRole('button', { name: 'Əmək kitabçası' }))
    type('Dəyişikliyin səbəbi (məcburi)', 'Əmək kitabçası boşdur')
    fireEvent.click(screen.getByRole('button', { name: 'Yadda saxla' }))
    await waitFor(() => expect(api.setPriorService).toHaveBeenCalledWith(
      'e1', { years: 0, months: 0, days: 0, source: 'WorkBook' }, 'Əmək kitabçası boşdur', 1))
  })

  it('what the server would refuse is said on the spot and not sent', async () => {
    renderCard()
    await openForm()
    type('İl', '3')
    type('Ay', '12')
    type('Gün', '0')
    fireEvent.click(screen.getByRole('button', { name: 'Digər sənəd' }))
    type('Dəyişikliyin səbəbi (məcburi)', 'sənəd')
    fireEvent.click(screen.getByRole('button', { name: 'Yadda saxla' }))
    expect(screen.getByRole('alert').textContent).toBe('Ay 0–11 arasında olmalıdır — 12 ay bir ildir')

    type('Ay', '1')
    type('İl', '61')
    fireEvent.click(screen.getByRole('button', { name: 'Yadda saxla' }))
    expect(screen.getByRole('alert').textContent).toBe('İl 60-dan çox ola bilməz')
    expect(api.setPriorService).not.toHaveBeenCalled()
  })

  it('a document has to be named', async () => {
    renderCard()
    await openForm()
    type('İl', '1')
    type('Ay', '0')
    type('Gün', '0')
    type('Dəyişikliyin səbəbi (məcburi)', 'sənəd')
    fireEvent.click(screen.getByRole('button', { name: 'Yadda saxla' }))
    expect(screen.getByRole('alert').textContent).toBe('Stajın götürüldüyü sənədi seçin')
    expect(api.setPriorService).not.toHaveBeenCalled()
  })

  it('somebody else saved first: theirs is shown and the form stays open for a second look', async () => {
    api.setPriorService.mockResolvedValueOnce({ status: 409, data: { error: 'VersionConflict', version: 2 } })
    renderCard()
    await openForm()
    api.getHrCard.mockResolvedValue(ok(card({ priorService: { years: 1, months: 0, days: 0, source: 'OtherDocument' }, version: 2 })))
    type('İl', '3')
    type('Ay', '2')
    type('Gün', '10')
    fireEvent.click(screen.getByRole('button', { name: 'ƏMAS çıxarışı' }))
    type('Dəyişikliyin səbəbi (məcburi)', 'ƏMAS çıxarışı')
    fireEvent.click(screen.getByRole('button', { name: 'Yadda saxla' }))

    expect((await screen.findByRole('alert')).textContent).toMatch(/başqa administrator indicə dəyişib/)
    expect(await screen.findByText('1 il')).toBeTruthy()
    expect(api.getHrCard).toHaveBeenCalledTimes(2)
    // What was typed is still there — a second look, not a second typing.
    expect((screen.getByLabelText('İl') as HTMLInputElement).value).toBe('3')

    api.setPriorService.mockResolvedValueOnce(ok(card({ priorService: EMAS, version: 3 })))
    fireEvent.click(screen.getByRole('button', { name: 'Yadda saxla' }))
    await waitFor(() => expect(api.setPriorService).toHaveBeenLastCalledWith('e1', EMAS, 'ƏMAS çıxarışı', 2))
  })

  it('marking a known value unknown again needs a reason and sends nothing in its place', async () => {
    api.getHrCard.mockResolvedValue(ok(card({ priorService: { years: 2, months: 0, days: 0, source: 'WorkBook' }, gaps: [] })))
    api.setPriorService.mockResolvedValue(ok(card({ version: 2 })))
    renderCard()
    await openForm('Əvvəlki stajı dəyiş')
    fireEvent.click(screen.getByRole('button', { name: '«Məlum deyil» kimi qeyd et' }))
    expect(screen.getByText(/«Məlum deyil» kimi qeyd ediləcək/)).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'Təsdiqlə' }))
    expect(screen.getByRole('alert').textContent).toMatch(/səbəbini yazın/)
    type('Dəyişikliyin səbəbi (məcburi)', 'Səhv işçiyə yazılmışdı')
    fireEvent.click(screen.getByRole('button', { name: 'Təsdiqlə' }))
    await waitFor(() => expect(api.setPriorService).toHaveBeenCalledWith('e1', null, 'Səhv işçiyə yazılmışdı', 1))
  })

  it('a dropped connection is said as such', async () => {
    api.setPriorService.mockRejectedValue(new TypeError('Failed to fetch'))
    renderCard()
    await openForm()
    fireEvent.click(screen.getByLabelText('Əvvəlki iş stajı yoxdur'))
    fireEvent.click(screen.getByRole('button', { name: 'Əmək kitabçası' }))
    type('Dəyişikliyin səbəbi (məcburi)', 'yoxlanıldı')
    fireEvent.click(screen.getByRole('button', { name: 'Yadda saxla' }))
    expect((await screen.findByRole('alert')).textContent).toBe('Bağlantı alınmadı — internet bağlantısını yoxlayıb yenidən cəhd edin')
    // Nothing lost: the form is still open to try again.
    expect(screen.getByRole('button', { name: 'Yadda saxla' })).toBeTruthy()
  })

  it('one’s own card refused by the server is said in words', async () => {
    api.setPriorService.mockResolvedValue({ status: 403, data: { error: 'OwnHrProfile' } })
    renderCard()
    await openForm()
    fireEvent.click(screen.getByLabelText('Əvvəlki iş stajı yoxdur'))
    fireEvent.click(screen.getByRole('button', { name: 'Əmək kitabçası' }))
    type('Dəyişikliyin səbəbi (məcburi)', 'yoxlanıldı')
    fireEvent.click(screen.getByRole('button', { name: 'Yadda saxla' }))
    expect((await screen.findByRole('alert')).textContent).toMatch(/Öz HR məlumatlarınızı dəyişə bilməzsiniz/)
  })
})

describe('the history', () => {
  const item = (over: Partial<HrHistoryItem>): HrHistoryItem => ({
    atUtc: '2026-12-29T08:00:00Z', byName: 'Admin Əliyev', bySupport: false, from: null, to: EMAS, reason: 'ƏMAS çıxarışı',
    ...over,
  })

  it('the newest change first and on its own, support named as support, the rest one tap away', async () => {
    // Sent out of order on purpose: the card puts the newest first itself.
    api.getHrHistory.mockResolvedValue(ok([
      item({}),
      item({ atUtc: '2026-12-27T08:00:00Z', from: null, to: { years: 1, months: 0, days: 0, source: 'OtherDocument' } }),
      item({ atUtc: '2026-12-29T09:15:00Z', byName: 'Admin Əliyev', bySupport: true, from: EMAS, to: null, reason: 'Səhv işçi' }),
      item({ atUtc: '2026-12-28T08:00:00Z', from: { years: 1, months: 0, days: 0, source: 'OtherDocument' }, to: null }),
    ]))
    const { container } = renderCard()
    await screen.findByText('Dəyişiklik tarixçəsi')
    const rows = () => [...container.querySelectorAll('.hrp-hist li')]
    expect(rows()).toHaveLength(1)
    expect(rows()[0].textContent).toContain('29.12.2026 13:15 · Dəstək xidməti')
    expect(rows()[0].textContent).toContain('Əvvəlki iş stajı: 3 il 2 ay 10 gün (ƏMAS çıxarışı) → Məlum deyil')
    expect(rows()[0].textContent).toContain('Səbəb: Səhv işçi')

    const more = screen.getByRole('button', { name: 'Əvvəlki dəyişikliklər (3)' })
    expect(more.getAttribute('aria-expanded')).toBe('false')
    fireEvent.click(more)
    expect(rows()).toHaveLength(4)
    expect(rows().map((r) => r.querySelector('.hrp-hist-m')!.textContent!.slice(0, 16))).toEqual([
      '29.12.2026 13:15', '29.12.2026 12:00', '28.12.2026 12:00', '27.12.2026 12:00',
    ])
    expect(rows()[1].textContent).toContain('Əvvəlki iş stajı: Məlum deyil → 3 il 2 ay 10 gün (ƏMAS çıxarışı)')
    const less = screen.getByRole('button', { name: 'Əvvəlki dəyişiklikləri gizlət' })
    expect(less.getAttribute('aria-expanded')).toBe('true')
    fireEvent.click(less)
    expect(rows()).toHaveLength(1)
  })

  it('a single change has nothing to fold', async () => {
    api.getHrHistory.mockResolvedValue(ok([item({})]))
    const { container } = renderCard()
    await screen.findByText('Dəyişiklik tarixçəsi')
    expect(container.querySelectorAll('.hrp-hist li')).toHaveLength(1)
    expect(screen.queryByRole('button', { name: /Əvvəlki dəyişikliklər/ })).toBeNull()
  })
})

describe('arriving from the HR list', () => {
  afterEach(() => window.history.replaceState(null, '', '/'))

  it('…#hr-prior opens the form on its first field when nothing is entered yet', async () => {
    window.history.replaceState(null, '', '/admin/employees/e1#hr-prior')
    renderCard({ fullName: 'Məmmədova Aysel', locationName: 'Baş ofis' })
    const form = await screen.findByRole('group', { name: 'Əvvəlki iş stajını daxil et' })
    expect(form.querySelector('.hrp-form-who')!.textContent).toBe('Məmmədova AyselBaş ofis')
    await waitFor(() => expect(document.activeElement).toBe(screen.getByLabelText('İl')))
  })

  it('…#hr-prior only shows the card to somebody who may not change it, or when it is already entered', async () => {
    window.history.replaceState(null, '', '/admin/employees/e1#hr-prior')
    api.getHrCard.mockResolvedValue(ok(card({ isSelf: true, canEdit: false })))
    renderCard()
    await screen.findByText(/Öz HR məlumatlarınızı dəyişə bilməzsiniz/)
    expect(screen.queryByRole('group', { name: /Əvvəlki iş stajını/ })).toBeNull()
    cleanup()

    api.getHrCard.mockResolvedValue(ok(card({ priorService: EMAS, gaps: [] })))
    renderCard()
    await screen.findByText('3 il 2 ay 10 gün')
    expect(screen.queryByRole('group', { name: /Əvvəlki iş stajını/ })).toBeNull()
  })

  it('…#hr does not open the form', async () => {
    window.history.replaceState(null, '', '/admin/employees/e1#hr')
    renderCard()
    await screen.findByText('5 il 9 ay 15 gün')
    expect(screen.queryByRole('group', { name: /Əvvəlki iş stajını/ })).toBeNull()
  })
})
