// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { attachmentName, downloadPayrollExcel } from './admin'

/**
 * The payroll file's name says which payroll it is — «…_yekun.xlsx» on the company-level «Hamısı», «…_filial-baxis-
 * yekun-deyil.xlsx» on a branch view (item 4 of 08.12.2026). The page names the download from the server's
 * Content-Disposition, which reaches it across origins only because the API exposes it (SpaCors — independent audit
 * 09.12.2026, AUD-04). ASP.NET sends the plain `filename=` and the RFC 5987 `filename*=UTF-8''…` together.
 */
describe('the payroll file name', () => {
  it('reads the name the server sends — both forms, the RFC 5987 one first', () => {
    expect(
      attachmentName(
        "attachment; filename=maas_2026-12-01_2026-12-31_yekun.xlsx; filename*=UTF-8''maas_2026-12-01_2026-12-31_yekun.xlsx",
      ),
    ).toBe('maas_2026-12-01_2026-12-31_yekun.xlsx')
    expect(attachmentName('attachment; filename=maas_2026-12-01_2026-12-31_filial-baxis-yekun-deyil.xlsx')).toBe(
      'maas_2026-12-01_2026-12-31_filial-baxis-yekun-deyil.xlsx',
    )
    expect(attachmentName('attachment; filename="maas_2026-12-01_2026-12-31_yekun.xlsx"')).toBe(
      'maas_2026-12-01_2026-12-31_yekun.xlsx',
    )
    // Percent-encoded, and with a language tag.
    expect(attachmentName("attachment; filename*=UTF-8''ma%C9%99%C5%9F_yekun.xlsx")).toBe('maəş_yekun.xlsx')
    expect(attachmentName("attachment; filename*=utf-8'az'maas_yekun.xlsx")).toBe('maas_yekun.xlsx')
    expect(attachmentName("attachment; filename=plain.xlsx; filename*=UTF-8''star.xlsx")).toBe('star.xlsx')
  })

  it('reads nothing when there is nothing to read', () => {
    expect(attachmentName(null)).toBeNull()
    expect(attachmentName(undefined)).toBeNull()
    expect(attachmentName('')).toBeNull()
    expect(attachmentName('attachment')).toBeNull()
  })
})

describe('downloadPayrollExcel', () => {
  let saved: string[]

  beforeEach(() => {
    saved = []
    vi.stubGlobal('localStorage', { getItem: () => 'jwt', setItem: () => undefined, removeItem: () => undefined })
    URL.createObjectURL = vi.fn(() => 'blob:payroll')
    URL.revokeObjectURL = vi.fn()
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
      saved.push(this.download)
    })
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  function answer(disposition: string | null) {
    vi.stubGlobal('fetch', vi.fn(async () => ({
      ok: true,
      status: 200,
      blob: async () => new Blob([new Uint8Array([1, 2, 3])]),
      headers: { get: (name: string) => (name.toLowerCase() === 'content-disposition' ? disposition : null) },
    })))
  }

  it('saves the file under the server’s name — the branch view keeps «filial-baxis-yekun-deyil»', async () => {
    answer(
      "attachment; filename=maas_2026-12-01_2026-12-31_filial-baxis-yekun-deyil.xlsx; " +
        "filename*=UTF-8''maas_2026-12-01_2026-12-31_filial-baxis-yekun-deyil.xlsx",
    )

    await downloadPayrollExcel('2026-12-01', '2026-12-31', 'L1')

    expect(saved).toEqual(['maas_2026-12-01_2026-12-31_filial-baxis-yekun-deyil.xlsx'])
    const [url, init] = (fetch as unknown as ReturnType<typeof vi.fn>).mock.calls[0]!
    expect(String(url)).toContain('/api/reports/payroll/export?from=2026-12-01&to=2026-12-31&locationId=L1')
    expect((init as { headers: Record<string, string> }).headers.Authorization).toBe('Bearer jwt')
  })

  it('keeps the old name when the server’s cannot be read', async () => {
    answer(null)

    await downloadPayrollExcel('2026-12-01', '2026-12-31')

    expect(saved).toEqual(['maas_2026-12-01_2026-12-31.xlsx'])
  })
})
