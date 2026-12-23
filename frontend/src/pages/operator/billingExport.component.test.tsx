// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { BillingResponse, BillingRow } from '../../api/admin'
import { BillingPage } from './BillingPage'

/**
 * «Hesabatı çıxar»: one press downloads the month on the screen — all of it, or exactly the rows left after a search or
 * a filter — and a file that did not come says so.
 */

const api = vi.hoisted(() => ({ getBilling: vi.fn(), downloadBillingExport: vi.fn() }))
vi.mock('../../api/admin', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../api/admin')>()),
  ...api,
}))

function row(tenantId: string, displayName: string, isPaid: boolean): BillingRow {
  return {
    tenantId, slug: tenantId, displayName, plan: null, autoPackage: 'Start', ratePerEmployee: 4, locationCount: 1,
    locationFee: 5, liveAmount: 25, isActive: true, employeeCount: 5, amount: 25, priceOverride: null, isPaid,
    paidAtUtc: null, note: null, settled: isPaid, exempt: false,
  }
}

function month(rows: BillingRow[]): { status: number; data: BillingResponse } {
  const paidCount = rows.filter((r) => r.isPaid).length
  return {
    status: 200,
    data: {
      year: 2026, month: 12, packages: [], rows,
      totals: {
        billed: 25 * rows.length, collected: 25 * paidCount, outstanding: 25 * (rows.length - paidCount),
        paidCount, totalCount: rows.length, exemptCount: 0,
      },
    },
  }
}

const button = () => screen.getByRole('button', { name: /Hesabatı çıxar/ }) as HTMLButtonElement
const now = new Date()
const thisMonth = [now.getUTCFullYear(), now.getUTCMonth() + 1] as const

beforeEach(() => {
  api.getBilling.mockResolvedValue(month([row('a', 'Alfa', true), row('b', 'Beta', false)]))
  api.downloadBillingExport.mockResolvedValue(true)
})
afterEach(() => { cleanup(); vi.clearAllMocks() })

describe('Ödənişlər — hesabat çıxarışı', () => {
  it('downloads the whole month on the screen with one press', async () => {
    render(<BillingPage />)
    await screen.findByText('Alfa')
    fireEvent.click(button())
    await waitFor(() => expect(api.downloadBillingExport).toHaveBeenCalledTimes(1))
    expect(api.downloadBillingExport).toHaveBeenCalledWith(...thisMonth, undefined)
  })

  it('downloads only the rows left on the screen when the list is narrowed', async () => {
    render(<BillingPage />)
    await screen.findByText('Alfa')
    fireEvent.click(screen.getByRole('button', { name: /^Gözləyir/ }))
    fireEvent.click(button())
    await waitFor(() => expect(api.downloadBillingExport).toHaveBeenCalledWith(...thisMonth, ['b']))
  })

  it('cannot be pressed while nothing is on the screen — an empty selection must not mean everybody', async () => {
    render(<BillingPage />)
    expect(button().disabled).toBe(true)
    await screen.findByText('Alfa')
    fireEvent.change(screen.getByRole('searchbox'), { target: { value: 'yoxdur belə' } })
    expect(button().disabled).toBe(true)
  })

  it('says so when the file did not come', async () => {
    api.downloadBillingExport.mockResolvedValueOnce(false)
    render(<BillingPage />)
    await screen.findByText('Alfa')
    fireEvent.click(button())
    expect(await screen.findByText('Hesabat hazırlanmadı')).toBeTruthy()

    api.downloadBillingExport.mockRejectedValueOnce(new Error('offline'))
    fireEvent.click(button())
    expect(await screen.findByText(/internet bağlantısını yoxlayın/)).toBeTruthy()
    expect(button().disabled).toBe(false)
  })
})
