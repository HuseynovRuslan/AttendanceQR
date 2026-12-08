// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { formatMoney } from '../../lib/money'
import { EmploymentDatesCard } from './EmploymentDatesCard'
import { PayrollPage } from './PayrollPage'

/**
 * Round 2 of the DAT-002 / DAT-003 fix, on screen (the owner's review, 2026-12):
 * 1. the payroll opens on the 1st of the month to today; the whole month is a choice of its own, and its forecast is a
 *    section apart — the money in the table stops at today;
 * 2. a change of the hire or leaving date needs a reason, and the card lists the changes;
 * 3. an employment period nobody entered is said — on the payroll and on the card — and never guessed.
 * The clock is Tuesday 8 December 2026, 08:00 in Bakı.
 */

const net = vi.hoisted(() => ({
  calls: [] as { path: string; method: string; body?: unknown }[],
  payroll: (() => null) as (path: string) => unknown,
  history: [] as unknown[],
  putAnswer: null as unknown,
  putStatus: 200,
  locations: [] as unknown[],
}))

vi.mock('../../api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../api/client')>()),
  apiRequest: vi.fn(async (path: string, options?: { method?: string; body?: unknown }) => {
    const method = options?.method ?? 'GET'
    net.calls.push({ path, method, body: options?.body })
    if (path.startsWith('/api/reports/payroll?')) return { status: 200, data: net.payroll(path) }
    if (path === '/api/reports/my-locations') return { status: 200, data: net.locations }
    if (path.endsWith('/employment-dates/history')) return { status: 200, data: net.history }
    if (path.endsWith('/employment-dates') && method === 'PUT') return { status: net.putStatus, data: net.putAnswer }
    return { status: 404, data: null }
  }),
}))
// The name cell links to the profile through the auth context; the payroll's own logic is what is under test here.
vi.mock('../../components/EmployeeLink', () => ({
  EmployeeLink: ({ name }: { name: string }) => <>{name}</>,
}))

/** 08:00 in Bakı (UTC+4) on Tuesday 8 December 2026. */
const DEC8_MORNING = new Date('2026-12-08T04:00:00Z')

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(DEC8_MORNING)
  net.calls = []
  net.history = []
  net.putAnswer = null
  net.putStatus = 200
  net.locations = []
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
})

function line(over: Record<string, unknown> = {}) {
  return {
    employeeId: 'e1', employeeName: 'Ay Ortası', locationName: 'Mərkəz', monthlySalary: 660,
    scheduledDays: 6, workDays: 5, absentDays: 0, leaveDays: 0, tripDays: 0, permissionDays: 0, overtimeHours: 0,
    earlyLeaveHours: 0, earlyArriveHours: 0, perDay: 30, deduction: 0, payable: 180, normDays: 22, accrued: 180,
    notes: null, months: null, missingDayRows: 0,
    ...over,
  }
}

function report(path: string, over: Record<string, unknown> = {}) {
  const q = new URLSearchParams(path.split('?')[1])
  return {
    from: q.get('from'), to: q.get('to'), scopeLabel: 'Bütün filiallar', rows: [line()],
    totalMonthlySalary: 660, totalDeduction: 0, totalPayable: 180, totalAccrued: 180,
    actualTo: q.get('to'), forecastFrom: null,
    ...over,
  }
}

const payrollCalls = () => net.calls.filter((c) => c.path.startsWith('/api/reports/payroll?')).map((c) => c.path)
const cell = (label: string) => document.querySelector(`td[data-label="${label}"]`)?.textContent

describe('payroll page (round 2)', () => {
  it('opens on the 1st of the month to today, with no forecast', async () => {
    net.payroll = (path) => report(path)
    render(<PayrollPage />)

    await waitFor(() => expect(cell('Ödəniləcək')).toBe(formatMoney(180)))
    expect(payrollCalls()).toEqual(['/api/reports/payroll?from=2026-12-01&to=2026-12-08'])
    expect(screen.getByRole('button', { name: 'Bu ay — bu günə qədər' }).getAttribute('aria-pressed')).toBe('true')
    expect(screen.queryByText('Proqnoz — faktiki hesablama deyil')).toBeNull()
  })

  it('loads the whole month only when asked, and keeps its forecast apart from the money', async () => {
    net.payroll = (path) =>
      path.includes('to=2026-12-31')
        ? report(path, {
            actualTo: '2026-12-08', forecastFrom: '2026-12-09',
            rows: [line({ forecastDays: 16, forecastUnpaidDays: 0, forecastAccrued: 660, forecastDeduction: 0, forecastPayable: 660 })],
            totalForecastAccrued: 660, totalForecastDeduction: 0, totalForecastPayable: 660,
          })
        : report(path)
    render(<PayrollPage />)
    await waitFor(() => expect(cell('Ödəniləcək')).toBe(formatMoney(180)))

    fireEvent.click(screen.getByRole('button', { name: 'Tam ay — proqnozla' }))

    await waitFor(() => expect(screen.getByText('Proqnoz — faktiki hesablama deyil')).toBeTruthy())
    expect(payrollCalls().slice(-1)[0]).toBe('/api/reports/payroll?from=2026-12-01&to=2026-12-31')
    // The table pays what has been earned — the eight days so far, not the month.
    expect(cell('Hesablanan')).toBe(formatMoney(180))
    expect(cell('Ödəniləcək')).toBe(formatMoney(180))
    // …and says how far its figures run.
    expect(screen.getByText(/Faktiki hesablama: 01\.12\.2026 — 08\.12\.2026 \(bu günə qədər\)/)).toBeTruthy()
    // The forecast is the forecast's own table.
    expect(cell('Qalan iş günü')).toBe('16')
    expect(cell('Proqnoz (bütün dövr): ödəniləcək')).toBe(formatMoney(660))
    expect(cell('Faktiki ödəniləcək')).toBe(formatMoney(180))
    // …and says the 660 is the whole month — the 180 inside it — so nobody adds the two (the review, 2026-12).
    expect(screen.getByText(/faktiki məbləğ və qalan günlər birlikdə/)).toBeTruthy()
  })

  it('says a period that has not begun has nothing to show, instead of a forecast of 0 ₼', async () => {
    net.payroll = (path) => report(path, {
      rows: [], totalMonthlySalary: 0, totalPayable: 0, totalAccrued: 0,
      actualTo: null, forecastFrom: '2027-01-01',
      totalForecastAccrued: 0, totalForecastDeduction: 0, totalForecastPayable: 0,
    })
    render(<PayrollPage />)

    await waitFor(() => expect(screen.getByText(/başlamamış dövr üçün göstərilmir/)).toBeTruthy())
    expect(screen.queryByText('Proqnoz — faktiki hesablama deyil')).toBeNull()
  })

  it('warns that a branch on its own can pay a person who moved mid-month twice', async () => {
    net.locations = [{ id: 'L1', name: 'Mərkəz' }]
    net.payroll = (path) => report(path, { rows: [line({ notes: ['MissingDayRows'], missingDayRows: 11 })] })
    render(<PayrollPage />)
    await waitFor(() => expect(cell('Ödəniləcək')).toBe(formatMoney(180)))
    // All branches: the gap is only the line's own note.
    expect(screen.queryByText(/Filial seçilib\./)).toBeNull()

    await waitFor(() => expect(screen.getByRole('option', { name: 'Mərkəz' })).toBeTruthy())
    fireEvent.change(screen.getByRole('combobox'), { target: { value: 'L1' } })
    fireEvent.click(screen.getByRole('button', { name: 'Yüklə' }))

    await waitFor(() => expect(screen.getByText(/Filial seçilib\./)).toBeTruthy())
    expect(payrollCalls().slice(-1)[0]).toContain('locationId=L1')
    expect(screen.getByText(/maaşı hər iki filialın hesabatında tam görünə bilər/)).toBeTruthy()
  })

  it('warns about lines whose employment period nobody entered, and can show only those', async () => {
    net.payroll = (path) =>
      report(path, {
        rows: [
          line({ employeeId: 'a', employeeName: 'Tarixsiz', notes: ['EmploymentUnknown'] }),
          line({ employeeId: 'b', employeeName: 'Deaktiv', notes: ['NoTerminationDate'] }),
          line({ employeeId: 'c', employeeName: 'Tarixli', notes: ['Prorated'], hireDate: '2026-12-03' }),
        ],
      })
    render(<PayrollPage />)

    await waitFor(() => expect(screen.getByText(/Diqqət: 2 işçinin əmək müddəti məlum deyil/)).toBeTruthy())
    expect(screen.getByText(/Tarixlər avtomatik təxmin edilmir/)).toBeTruthy()
    expect(screen.getByText('Tarixli')).toBeTruthy()

    fireEvent.click(screen.getByRole('checkbox', { name: 'Yalnız bunları göstər' }))

    expect(screen.queryByText('Tarixli')).toBeNull()
    expect(screen.getByText('Tarixsiz')).toBeTruthy()
    expect(screen.getByText('Deaktiv')).toBeTruthy()
  })

  it('words a line with working days that have no row, with their count', async () => {
    net.payroll = (path) => report(path, { rows: [line({ notes: ['MissingDayRows'], missingDayRows: 3 })] })
    render(<PayrollPage />)

    await waitFor(() => expect(screen.getByText(/^3 iş günü üçün davamiyyət qeydi yoxdur/)).toBeTruthy())
  })
})

describe('employment dates card (round 2)', () => {
  function card(over: Partial<Parameters<typeof EmploymentDatesCard>[0]> = {}) {
    const onSaved = vi.fn()
    render(
      <EmploymentDatesCard
        employeeId="e1" hireDate={null} terminationDate={null} isActive canEdit onSaved={onSaved} {...over}
      />,
    )
    return { onSaved }
  }

  it('says the employment period is unknown when no hire date is entered, and fills nothing in', async () => {
    card()
    expect(screen.getByText(/Əmək müddəti məlum deyil:/)).toBeTruthy()
    const [hire, leave] = Array.from(document.querySelectorAll('input[type="date"]')) as HTMLInputElement[]
    expect(hire!.value).toBe('')
    expect(leave!.value).toBe('')
  })

  it('says nothing of the kind once a hire date is entered', () => {
    card({ hireDate: '2024-03-01' })
    expect(screen.queryByText(/Əmək müddəti məlum deyil:/)).toBeNull()
  })

  it('will not save a change without a reason', async () => {
    card()
    fireEvent.change(document.querySelectorAll('input[type="date"]')[0]!, { target: { value: '2024-03-01' } })
    fireEvent.click(screen.getByRole('button', { name: 'Yadda saxla' }))

    expect(screen.getByText(/Dəyişikliyin səbəbini yazın/)).toBeTruthy()
    expect(net.calls.some((c) => c.method === 'PUT')).toBe(false)
  })

  it('sends the reason with the dates and lists the change afterwards', async () => {
    const { onSaved } = card()
    await waitFor(() => expect(net.calls.some((c) => c.path.endsWith('/history'))).toBe(true))
    fireEvent.change(document.querySelectorAll('input[type="date"]')[0]!, { target: { value: '2024-03-01' } })
    fireEvent.change(screen.getByLabelText('Dəyişikliyin səbəbi (məcburi)'), { target: { value: '  Əmr №12  ' } })
    net.putAnswer = { id: 'e1', hireDate: '2024-03-01', terminationDate: null }
    net.history = [{
      atUtc: '2026-12-08T04:00:00Z', byName: 'Admin', bySupport: false,
      hireFrom: null, hireTo: '2024-03-01', terminationFrom: null, terminationTo: null, reason: 'Əmr №12',
    }]

    fireEvent.click(screen.getByRole('button', { name: 'Yadda saxla' }))

    await waitFor(() => expect(screen.getByText('Dəyişiklik tarixçəsi')).toBeTruthy())
    expect(net.calls.find((c) => c.method === 'PUT')?.body).toEqual({
      hireDate: '2024-03-01', terminationDate: null, reason: 'Əmr №12',
    })
    expect(onSaved).toHaveBeenCalledWith('2024-03-01', null)
    expect(screen.getByText('Səbəb: Əmr №12')).toBeTruthy()
    expect(screen.getByText(/Admin$/)).toBeTruthy()
    expect(screen.getByText('01.03.2024')).toBeTruthy()
  })

  it('names a change made by support as support', async () => {
    net.history = [{
      atUtc: '2026-12-08T04:00:00Z', byName: 'Admin', bySupport: true,
      hireFrom: '2024-03-01', hireTo: '2024-03-01', terminationFrom: null, terminationTo: '2026-12-31', reason: 'Ərizə',
    }]
    card({ hireDate: '2024-03-01', terminationDate: '2026-12-31' })

    await waitFor(() => expect(screen.getByText(/Dəstək xidməti/)).toBeTruthy())
    // Only the date that changed is listed.
    expect(screen.queryByText(/İşə qəbul:/)).toBeNull()
    expect(screen.getByText(/İşdən çıxma:/)).toBeTruthy()
  })

  it('shows the server-side refusal of an over-long reason in words', async () => {
    card()
    fireEvent.change(document.querySelectorAll('input[type="date"]')[0]!, { target: { value: '2024-03-01' } })
    fireEvent.change(screen.getByLabelText('Dəyişikliyin səbəbi (məcburi)'), { target: { value: 'səbəb' } })
    net.putStatus = 400
    net.putAnswer = { error: 'ReasonTooLong', max: 300 }

    fireEvent.click(screen.getByRole('button', { name: 'Yadda saxla' }))

    await waitFor(() => expect(screen.getByText('Səbəb 300 simvoldan uzun ola bilməz')).toBeTruthy())
  })
})
