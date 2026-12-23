// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { BillingResponse, BillingRow, MyBilling } from '../../api/admin'
import { BillingPage as CustomerBillingPage } from '../admin/BillingPage'
import { BillingPage } from './BillingPage'
import { OperatorContext } from './OperatorContext'

/**
 * «Hələ ödəniş etmir»: chosen from the package list like any package. The company stays on the list and says what it is,
 * has no amount and nothing to mark, is not a debtor, and its own admin is not shown a bill.
 */

const api = vi.hoisted(() => ({ getBilling: vi.fn(), setBillingPackage: vi.fn(), getMyBilling: vi.fn() }))
vi.mock('../../api/admin', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../api/admin')>()),
  ...api,
}))

function row(tenantId: string, displayName: string, extra: Partial<BillingRow> = {}): BillingRow {
  return {
    tenantId, slug: tenantId, displayName, plan: null, autoPackage: 'Start', ratePerEmployee: 4, locationCount: 1,
    locationFee: 5, liveAmount: 25, isActive: true, employeeCount: 5, amount: 25, priceOverride: null, isPaid: false,
    paidAtUtc: null, note: null, settled: false, exempt: false, ...extra,
  }
}

const EXEMPT: Partial<BillingRow> = {
  plan: 'Ödənişsiz', ratePerEmployee: 0, locationFee: 0, liveAmount: 0, amount: 0, exempt: true,
}

function month(rows: BillingRow[]): { status: number; data: BillingResponse } {
  const payers = rows.filter((r) => !r.exempt)
  const billed = payers.reduce((a, r) => a + r.amount, 0)
  const collected = payers.filter((r) => r.isPaid).reduce((a, r) => a + r.amount, 0)
  return {
    status: 200,
    data: {
      year: 2026, month: 12, rows,
      packages: [
        { name: 'Start', ratePerEmployee: 4, locationFee: 5, nonPaying: false },
        { name: 'Ödənişsiz', ratePerEmployee: 0, locationFee: 0, nonPaying: true },
      ],
      totals: {
        billed, collected, outstanding: billed - collected, paidCount: payers.filter((r) => r.isPaid).length,
        totalCount: payers.length, exemptCount: rows.length - payers.length,
      },
    },
  }
}

function open() {
  return render(
    <OperatorContext.Provider value={{ role: 'Full', permissions: ['Billing', 'ViewBusiness'] }}>
      <BillingPage />
    </OperatorContext.Provider>,
  )
}
const rowOf = (name: string) => screen.getByText(name).closest('tr') as HTMLElement

beforeEach(() => {
  api.getBilling.mockResolvedValue(month([row('a', 'Alfa'), row('b', 'Beta', EXEMPT)]))
  api.setBillingPackage.mockResolvedValue({ status: 200, data: {} })
})
afterEach(() => { cleanup(); vi.clearAllMocks(); vi.restoreAllMocks() })

describe('Ödənişlər — hələ ödəniş etmir', () => {
  it('shows the company as not paying, with no amount and nothing to mark', async () => {
    open()
    await screen.findByText('Beta')
    const beta = within(rowOf('Beta'))
    expect(beta.getByText('Ödəniş etmir')).toBeTruthy()
    expect(beta.getByText('—')).toBeTruthy()
    expect(beta.getByText('cəmə daxil deyil')).toBeTruthy()
    expect(beta.queryByRole('button', { name: 'Ödənildi' })).toBeNull()
    expect((beta.getByRole('combobox') as HTMLSelectElement).value).toBe('Ödənişsiz')
    expect(within(rowOf('Alfa')).getByRole('button', { name: 'Ödənildi' })).toBeTruthy()
    expect(screen.getByText('0 / 1')).toBeTruthy()
  })

  it('keeps it out of the debtors and gives it a filter of its own', async () => {
    open()
    await screen.findByText('Beta')
    fireEvent.click(screen.getByRole('button', { name: /^Gözləyir/ }))
    expect(screen.queryByText('Beta')).toBeNull()
    expect(screen.getByText('Alfa')).toBeTruthy()

    fireEvent.click(screen.getByRole('button', { name: /^Ödəniş etmir/ }))
    expect(screen.getByText('Beta')).toBeTruthy()
    expect(screen.queryByText('Alfa')).toBeNull()
  })

  it('has no such filter while every company pays', async () => {
    api.getBilling.mockResolvedValue(month([row('a', 'Alfa')]))
    open()
    await screen.findByText('Alfa')
    expect(screen.queryByRole('button', { name: /^Ödəniş etmir/ })).toBeNull()
  })

  it('is chosen from the package list, after saying what it does to the totals', async () => {
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(true)
    open()
    await screen.findByText('Alfa')
    fireEvent.change(within(rowOf('Alfa')).getByRole('combobox'), { target: { value: 'Ödənişsiz' } })
    await waitFor(() => expect(api.setBillingPackage).toHaveBeenCalledWith('a', { plan: 'Ödənişsiz' }))
    expect(confirm.mock.calls[0][0]).toContain('Hələ ödəniş etmir')
    expect(confirm.mock.calls[0][0]).toContain('cəmlərinə düşməyəcək')
  })

  it('starts a fixed price for it from an empty box — a «0» there would be saved as its price', async () => {
    open()
    await screen.findByText('Beta')
    fireEvent.change(within(rowOf('Beta')).getByRole('combobox'), { target: { value: '__fixed' } })
    const box = within(rowOf('Beta')).getByRole('textbox') as HTMLInputElement
    expect(box.value).toBe('')
    fireEvent.click(within(rowOf('Beta')).getByRole('button', { name: 'Saxla' }))
    expect(await screen.findByText(/Fərdi qiymət yanlışdır/)).toBeTruthy()
    expect(api.setBillingPackage).not.toHaveBeenCalled()
  })

  it('keeps a paid month as it is and says the company stops paying from the next one', async () => {
    api.getBilling.mockResolvedValue(month([
      row('b', 'Beta', { ...EXEMPT, exempt: false, amount: 25, isPaid: true, settled: true }),
    ]))
    open()
    await screen.findByText('Beta')
    const beta = within(rowOf('Beta'))
    expect(beta.getByText(/Ödənilib/)).toBeTruthy()
    expect(beta.getByText(/növbəti aydan: ödəniş etmir/)).toBeTruthy()
  })
})

describe('Abunəlik — the customer that does not pay yet', () => {
  it('reads that nothing is due instead of a bill of zeros', async () => {
    const mine: MyBilling = {
      plan: 'Ödənişsiz', packageByHeadcount: 'Biznes', onTrial: false, trialEndsAtUtc: null, trialDaysLeft: 0,
      trialEnded: false, employees: 12, locations: 2, maxEmployees: null, maxLocations: null, invoices: [],
      monthly: {
        amount: 0, isNegotiated: false, formulaAmount: 0, ratePerEmployee: 0, employeeTotal: 0, locationFee: 0,
        locationTotal: 0,
      },
    }
    api.getMyBilling.mockResolvedValue({ status: 200, data: mine })
    render(<CustomerBillingPage />)
    expect(await screen.findByText('Hazırda ödəniş tələb olunmur')).toBeTruthy()
    expect(screen.queryByText(/12 işçi ×/)).toBeNull()
  })
})
