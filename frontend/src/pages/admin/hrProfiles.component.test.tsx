// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { HrList, HrListRow } from '../../api/hr'
import { HrProfilesPage } from './HrProfilesPage'

/**
 * «HR məlumatları» — the HR list (HR Faza 1A), rendered: each person with what their card says, a missing hire date
 * and an account switched off told apart from leaving, every filter one request to the server with its count on it,
 * the newest answer winning, and a company without the module told so instead of shown a broken page. Only the
 * network is fake.
 */

const api = vi.hoisted(() => ({ getHrList: vi.fn(), getMyLocations: vi.fn() }))
vi.mock('../../api/hr', async (orig) => ({
  ...(await orig<typeof import('../../api/hr')>()),
  getHrList: api.getHrList,
}))
vi.mock('../../api/admin', () => ({ getMyLocations: api.getMyLocations }))

function row(over: Partial<HrListRow> = {}): HrListRow {
  return {
    id: 'e1', fullName: 'İsmayılov Vüsal', position: 'Operator', locationId: 'b1', locationName: 'Mərkəz', isActive: true,
    hireDate: '2021-03-15', terminationDate: null, state: 'Working', timeAtCompany: { years: 5, months: 9, days: 15 },
    workYear: { number: 6, start: '2026-03-15', end: '2027-03-14', endsAtTermination: false },
    priorService: null, gaps: ['PriorService'],
    ...over,
  }
}

const answer = (items: HrListRow[], over: Partial<HrList> = {}) => ({
  status: 200,
  data: {
    items, total: items.length, page: 1, pageSize: 25, counts: { all: 7, noHireDate: 3, incomplete: 5 }, asOf: '2026-12-29',
    ...over,
  } satisfies HrList,
})

const PEOPLE = [
  row(),
  row({
    id: 'e2', fullName: 'Babayev Elçin', position: null, hireDate: null, state: 'NoHireDate', timeAtCompany: null,
    workYear: null, gaps: ['HireDate', 'PriorService'],
  }),
  row({
    id: 'e3', fullName: 'Çələbiyev Orxan', hireDate: '2020-01-01', terminationDate: '2025-06-30', state: 'Left',
    timeAtCompany: { years: 5, months: 6, days: 0 },
    workYear: { number: 6, start: '2025-01-01', end: '2025-06-30', endsAtTermination: true },
    priorService: { years: 0, months: 0, days: 0, source: 'WorkBook' }, gaps: [],
  }),
  row({ id: 'e4', fullName: 'Deaktiv Kamran', isActive: false, hireDate: '2022-05-10', timeAtCompany: { years: 4, months: 7, days: 20 } }),
]

function renderPage(path = '/admin/hr') {
  return render(
    <MemoryRouter initialEntries={[path]}>
      <Routes>
        <Route path="/admin/hr" element={<HrProfilesPage />} />
      </Routes>
    </MemoryRouter>,
  )
}

/** A person's row. */
const rowOf = (name: string) => screen.getByRole('link', { name }).closest('li') as HTMLElement
/** The arguments of the newest request. */
const lastQuery = () => api.getHrList.mock.calls[api.getHrList.mock.calls.length - 1][0]
const group = (name: string) => within(screen.getByRole('group', { name }))

beforeEach(() => {
  api.getHrList.mockResolvedValue(answer(PEOPLE))
  api.getMyLocations.mockResolvedValue({ status: 200, data: [{ id: 'b1', name: 'Mərkəz' }, { id: 'b2', name: 'Sahil' }] })
})

afterEach(() => {
  cleanup()
  vi.clearAllMocks()
})

describe('the HR list', () => {
  it('each person with what their card says, and a way into the card', async () => {
    renderPage()
    await screen.findByRole('link', { name: 'İsmayılov Vüsal' })
    expect(screen.getByRole('heading', { level: 1, name: 'HR məlumatları' })).toBeTruthy()
    expect(screen.getByText(/\(29\.12\.2026 tarixinə\)/)).toBeTruthy()
    expect(screen.getByRole('link', { name: 'İsmayılov Vüsal' }).getAttribute('href')).toBe('/admin/employees/e1#hr')

    const vusal = within(rowOf('İsmayılov Vüsal'))
    expect(vusal.getByText('15.03.2021')).toBeTruthy()
    expect(vusal.getByText('5 il 9 ay 15 gün')).toBeTruthy()
    expect(vusal.getByText('6-cı')).toBeTruthy()
    expect(vusal.getByText('Məlum deyil')).toBeTruthy()

    // No hire date: said, and nothing counted from a date that is not there.
    const elcin = within(rowOf('Babayev Elçin'))
    expect(elcin.getByText('Yoxdur')).toBeTruthy()
    expect(elcin.getByText('İşə qəbul tarixi yoxdur')).toBeTruthy()
    expect(elcin.getByText('Vəzifə yazılmayıb')).toBeTruthy()
    expect(elcin.queryByText(/\d+ il/)).toBeNull()

    // Left: the time stops on the leaving date. Zero prior service is «Yoxdur» with its document.
    const orxan = within(rowOf('Çələbiyev Orxan'))
    expect(orxan.getByText('İşdən çıxıb')).toBeTruthy()
    expect(orxan.getByText('30.06.2025 tarixinədək')).toBeTruthy()
    expect(orxan.getByText('Yoxdur')).toBeTruthy()
    expect(orxan.getByText('Əmək kitabçası')).toBeTruthy()

    // A switched-off account is not a person who left.
    const kamran = within(rowOf('Deaktiv Kamran'))
    expect(kamran.getByText('Deaktiv hesab')).toBeTruthy()
    expect(kamran.queryByText('İşdən çıxıb')).toBeNull()
    expect(kamran.getByText('4 il 7 ay 20 gün')).toBeTruthy()
  })

  it('opens on the active accounts, with each gap filter’s count on it before it is pressed', async () => {
    renderPage()
    await screen.findByRole('link', { name: 'İsmayılov Vüsal' })
    expect(api.getHrList).toHaveBeenCalledTimes(1)
    expect(lastQuery()).toEqual({ search: '', locationId: undefined, status: 'active', gap: undefined, page: 1, pageSize: 25 })
    expect(group('Hesab').getByRole('button', { name: 'Aktiv' }).getAttribute('aria-pressed')).toBe('true')
    const gaps = group('Məlumatın tamlığı').getAllByRole('button').map((b) => b.textContent)
    expect(gaps).toEqual(['Hamısı7', 'İşə qəbul tarixi yoxdur3', 'Məlumatı natamam5'])
  })

  it('each filter is one request, the others kept, back to the first page', async () => {
    renderPage('/admin/hr?page=2')
    await screen.findByRole('link', { name: 'İsmayılov Vüsal' })
    expect(lastQuery().page).toBe(2)

    fireEvent.click(group('Məlumatın tamlığı').getByRole('button', { name: /İşə qəbul tarixi yoxdur/ }))
    await waitFor(() => expect(lastQuery()).toMatchObject({ gap: 'noHireDate', page: 1, status: 'active' }))

    fireEvent.click(group('Hesab').getByRole('button', { name: 'Deaktiv' }))
    await waitFor(() => expect(lastQuery()).toMatchObject({ gap: 'noHireDate', status: 'inactive', page: 1 }))

    await screen.findByRole('option', { name: 'Sahil' })
    fireEvent.change(screen.getByLabelText('Filial'), { target: { value: 'b2' } })
    await waitFor(() => expect(lastQuery()).toMatchObject({ gap: 'noHireDate', status: 'inactive', locationId: 'b2' }))

    fireEvent.click(group('Məlumatın tamlığı').getByRole('button', { name: /Məlumatı natamam/ }))
    await waitFor(() => expect(lastQuery()).toMatchObject({ gap: 'incomplete', status: 'inactive', locationId: 'b2' }))
  })

  it('the search waits for a pause in typing, then asks once', async () => {
    renderPage()
    await screen.findByRole('link', { name: 'İsmayılov Vüsal' })
    fireEvent.change(screen.getByLabelText('Axtarış'), { target: { value: 'ismayilov' } })
    expect(api.getHrList).toHaveBeenCalledTimes(1)
    await waitFor(() => expect(lastQuery()).toMatchObject({ search: 'ismayilov', page: 1 }))
    expect(api.getHrList).toHaveBeenCalledTimes(2)
  })

  it('pages through a long list', async () => {
    api.getHrList.mockResolvedValue(answer(PEOPLE, { total: 30 }))
    renderPage()
    await screen.findByRole('link', { name: 'İsmayılov Vüsal' })
    expect(screen.getByText('1–25')).toBeTruthy()
    expect(screen.getByText('1 / 2')).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'Növbəti səhifə' }))
    await waitFor(() => expect(lastQuery().page).toBe(2))
    expect(await screen.findByText('26–30')).toBeTruthy()
  })

  it('a gap filter with nobody left in it says so, and the filters can be cleared', async () => {
    api.getHrList.mockResolvedValue(answer([], { counts: { all: 7, noHireDate: 0, incomplete: 5 } }))
    renderPage('/admin/hr?gap=noHireDate')
    expect(await screen.findByText('Hamının məlumatı tamdır')).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'Filtrləri sıfırla' }))
    await waitFor(() => expect(lastQuery()).toMatchObject({ gap: undefined, status: 'active', search: '' }))
  })

  it('a slow answer to an old filter never overwrites a newer one', async () => {
    let first!: (v: unknown) => void
    api.getHrList.mockImplementationOnce(() => new Promise((resolve) => { first = resolve }))
    api.getHrList.mockResolvedValueOnce(answer([row({ id: 'e9', fullName: 'Sahil İşçisi', locationName: 'Sahil' })]))
    renderPage()
    fireEvent.click(group('Məlumatın tamlığı').getByRole('button', { name: /Məlumatı natamam/ }))
    await screen.findByRole('link', { name: 'Sahil İşçisi' })
    first(answer(PEOPLE))
    await new Promise((r) => setTimeout(r, 20))
    expect(screen.queryByRole('link', { name: 'İsmayılov Vüsal' })).toBeNull()
    expect(screen.getByRole('link', { name: 'Sahil İşçisi' })).toBeTruthy()
  })

  it('a company without the HR module is told so — not shown a load that failed', async () => {
    api.getHrList.mockResolvedValue({ status: 403, data: { error: 'FeatureDisabled', feature: 'hr_leave' } })
    renderPage()
    expect(await screen.findByRole('heading', { name: 'HR modulu bu şirkət üçün açılmayıb' })).toBeTruthy()
    expect(screen.queryByRole('button', { name: 'Yenidən yüklə' })).toBeNull()
  })

  it('a failed load is said, with a way to try again', async () => {
    api.getHrList.mockResolvedValueOnce({ status: 500, data: null })
    renderPage()
    expect((await screen.findByRole('alert')).textContent).toMatch(/Siyahı yüklənmədi/)
    fireEvent.click(screen.getByRole('button', { name: 'Yenidən yüklə' }))
    expect(await screen.findByRole('link', { name: 'İsmayılov Vüsal' })).toBeTruthy()
  })
})
