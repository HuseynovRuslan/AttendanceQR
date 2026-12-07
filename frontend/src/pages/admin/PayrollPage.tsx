import { useEffect, useState } from 'react'
import { EmployeeLink } from '../../components/EmployeeLink'
import {
  downloadPayrollExcel,
  getMyLocations,
  getPayroll,
  type LocationDto,
  type PayrollReport,
  type PayrollRow,
} from '../../api/admin'
import { IconDownload, IconX } from '../../components/icons'
import { companyMonthStart } from '../../lib/att'
import { fmtDate } from '../../lib/format'
import { formatMoney } from '../../lib/money'
import { absentCell, isPayrollWarning, monthBounds, payrollNoteText, unpaidCell } from '../../lib/payrollNotes'

// The company's current calendar month, first to last day. A payroll is a month: since audit DAT-003 a period pays the
// salary EARNED inside it, so the old default — the 1st to today — showed a part of the month's salary, and an
// accountant who paid from it on the 28th would have paid 28 days' worth. The whole month pays the salary less what
// has been deducted so far.
const thisMonth = () => monthBounds(companyMonthStart())

// «1 000,00 ₼»; a dash when the salary isn't set (so we never print a misleading 0 ₼).
function azn(n: number | null | undefined): string {
  if (n == null) return '—'
  return formatMoney(n)
}

/** A period across months is priced month by month, each on its own norm — the cell's tooltip lists them. */
function monthsTitle(r: PayrollRow): string | undefined {
  if (!r.months || r.months.length < 2) return undefined
  return r.months
    .map((m) => `${String(m.month).padStart(2, '0')}.${m.year}: norma ${m.normDays}, ödənilən ${m.paidDays} gün, ${azn(m.accrued)}`)
    .join('\n')
}

export function PayrollPage() {
  const [from, setFrom] = useState(() => thisMonth().from)
  const [to, setTo] = useState(() => thisMonth().to)
  const [locationId, setLocationId] = useState('')
  const [locations, setLocations] = useState<LocationDto[]>([])
  const [report, setReport] = useState<PayrollReport | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [loading, setLoading] = useState(false)
  const [exporting, setExporting] = useState(false)

  useEffect(() => {
    getMyLocations().then(({ status, data }) => {
      if (status === 200 && Array.isArray(data)) setLocations(data)
    })
  }, [])

  async function load() {
    setError(null)
    setLoading(true)
    setReport(null)
    const { status, data } = await getPayroll(from, to, locationId || undefined)
    if (status === 200 && data && 'rows' in data) setReport(data)
    else if (status === 403) setError('İcazəniz yoxdur')
    // InvalidRange: the end before the start, or more than a year.
    else if (status === 400) setError('Tarix aralığı yanlışdır: son tarix başlanğıcdan əvvəl ola bilməz, aralıq ən çox 1 il ola bilər')
    else setError('Hesabat yüklənmədi')
    setLoading(false)
  }

  // eslint-disable-next-line react-hooks/exhaustive-deps
  useEffect(() => {
    void load()
  }, [])

  async function onExport() {
    setError(null)
    setExporting(true)
    try {
      await downloadPayrollExcel(from, to, locationId || undefined)
    } catch {
      setError('Export alınmadı')
    } finally {
      setExporting(false)
    }
  }

  const noSalarySet = report && report.rows.length > 0 && report.rows.every((r) => r.monthlySalary == null)
  // A column for days somebody corrected themselves (the single-admin rule) — only when there is one.
  const hasSelf = !!report?.rows.some((r) => (r.selfCorrectedDays ?? 0) > 0)

  return (
    <div>
      <div className="card card-pad" style={{ marginBottom: 16 }}>
        <div style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'flex-end', gap: 12 }}>
          <div>
            <label className="form-label">Başlanğıc</label>
            <input className="inp" type="date" value={from} onChange={(e) => setFrom(e.target.value)} />
          </div>
          <div>
            <label className="form-label">Son</label>
            <input className="inp" type="date" value={to} onChange={(e) => setTo(e.target.value)} />
          </div>
          <div style={{ minWidth: 180 }}>
            <label className="form-label">Filial</label>
            <select className="inp" value={locationId} onChange={(e) => setLocationId(e.target.value)}>
              <option value="">Hamısı</option>
              {locations.map((l) => (
                <option key={l.id} value={l.id}>
                  {l.name}
                </option>
              ))}
            </select>
          </div>
          <button className="btn btn-primary" onClick={load} disabled={loading}>
            {loading ? 'Yüklənir…' : 'Yüklə'}
          </button>
          <button className="btn" onClick={onExport} disabled={exporting || !report}>
            <IconDownload />
            {exporting ? 'Hazırlanır…' : 'Excel export'}
          </button>
        </div>
        <p style={{ fontSize: 12, color: 'var(--c500)', marginTop: 10, marginBottom: 0 }}>
          Ödəniləcək = hesablanan − çıxılan. Hesablanan: tam ay üçün aylıq maaşın özü; ayın ortasında işə
          başlayan və ya işdən çıxan işçiyə əmək müddətinə düşən iş günlərinə mütənasib hissə (işçi kartındakı
          «Əmək müddəti» tarixlərinə görə). Çıxılan = gündəlik məbləğ × (icazəsiz qayıb + ödənişsiz məzuniyyətin
          iş günləri); gündəlik məbləğ = aylıq maaş ÷ norma — ayın iş günləri, işçinin öz qrafikinə görə, bayramlar
          çıxılmaqla. Ödənişsiz məzuniyyətə düşən istirahət və bayram günləri tutulmur. Bir neçə ayı əhatə edən
          aralıqda hər ay öz norması ilə ayrıca hesablanıb toplanır. Əlavə saatlar Excel faylında ayrıca
          göstərilir, pula çevrilmir.
        </p>
      </div>

      {error && (
        <div className="fb fb-err" style={{ marginBottom: 12 }}>
          <IconX />
          <span>{error}</span>
        </div>
      )}

      {noSalarySet && (
        <div className="fb fb-warn" style={{ marginBottom: 12 }}>
          <span>
            Heç bir işçidə aylıq maaş təyin edilməyib. İşçilər səhifəsindən hər işçiyə "Aylıq maaş"
            yazın — sonra bu cədvəl pulu hesablayacaq.
          </span>
        </div>
      )}

      {report && (
        <div className="tbl-wrap tbl-center-nums tbl-cards">
          <table>
            <thead>
              <tr>
                <th>İşçi</th>
                <th>Filial</th>
                <th className="num">Aylıq maaş</th>
                {/* The divisor: the person's working days in the whole month(s). «İş günü» is the part of them
                    this period pays for — inside the dates asked about and inside the employment. */}
                <th className="num" title="Ayın iş günləri (işçinin qrafikinə görə, bayramlar çıxılmaqla) — gündəlik məbləğ = maaş ÷ norma">Norma</th>
                <th className="num" title="Ödənilən iş günləri — seçilmiş aralıqda və əmək müddəti daxilində">İş günü</th>
                <th className="num">Gəlib</th>
                <th className="num">Qayıb</th>
                {/* One cell used to carry vacation + sick + unpaid + permission under a label naming
                    two of them. The accountant's sheet now names each; the screen has to match it. */}
                <th className="num">Məzuniyyət</th>
                <th className="num">Xəstəlik</th>
                <th className="num">Ödənişsiz</th>
                {/* Both were already in the Maaş sheet built from this same report and missing from
                    the screen, so the accountant's file and the screen it came from listed different
                    columns. İstirahət is not leave and never joins «Məzuniyyət»; Ezamiyyət is work. */}
                <th className="num">İstirahət</th>
                <th className="num">Ezamiyyət</th>
                <th className="num">İcazə</th>
                <th className="num">Hesablanan</th>
                <th className="num">Çıxılan</th>
                <th className="num">Ödəniləcək</th>
                {hasSelf && <th className="num" title="İşçinin özü düzəltdiyi günlər">Öz düzəlişi</th>}
              </tr>
            </thead>
            <tbody>
              {report.rows.map((r) => (
                <tr key={r.employeeId} style={{ opacity: r.monthlySalary == null ? 0.6 : 1 }}>
                  <td data-label="İşçi" style={{ fontWeight: 700, color: 'var(--c900)' }}>
                    <EmployeeLink id={r.employeeId} name={r.employeeName} />
                    {(r.hireDate || r.terminationDate) && (
                      <div className="muted" style={{ fontSize: 11.5, fontWeight: 400, marginTop: 2 }}>
                        {r.hireDate && <>İşə qəbul: {fmtDate(r.hireDate)}</>}
                        {r.hireDate && r.terminationDate && ' · '}
                        {r.terminationDate && <>İşdən çıxma: {fmtDate(r.terminationDate)}</>}
                      </div>
                    )}
                    {/* What to look at before paying this line — the same words the Excel sheet's «Qeyd» has. */}
                    {r.notes?.map((code) => (
                      <div
                        key={code}
                        style={{
                          fontSize: 11.5,
                          fontWeight: 400,
                          marginTop: 2,
                          color: isPayrollWarning(code) ? 'var(--clay)' : 'var(--c500)',
                        }}
                      >
                        {payrollNoteText(code)}
                      </div>
                    ))}
                  </td>
                  <td data-label="Filial">{r.locationName}</td>
                  <td data-label="Aylıq maaş" className="num mono">{azn(r.monthlySalary)}</td>
                  <td data-label="Norma" className="num mono">{r.normDays ?? '—'}</td>
                  <td data-label="İş günü" className="num mono">{r.scheduledDays}</td>
                  <td data-label="Gəlib" className="num mono">{r.workDays}</td>
                  <td data-label="Qayıb" className="num mono" style={{ color: r.absentDays > 0 ? 'var(--clay)' : undefined }}>
                    {absentCell(r)}
                  </td>
                  <td data-label="Məzuniyyət" className="num mono">{r.vacationDays ?? r.leaveDays}</td>
                  <td data-label="Xəstəlik" className="num mono">{r.sickDays ?? 0}</td>
                  {/* Calendar days, as the tabel prints «ÖM»; the working days among them — the ones charged — in
                      brackets when they differ (DAT-002: a Sunday inside the leave costs nothing). */}
                  <td data-label="Ödənişsiz" className="num mono" title="Ödənişsiz məzuniyyət günləri; mötərizədə — maaşdan tutulan iş günləri">
                    {unpaidCell(r)}
                  </td>
                  <td data-label="İstirahət" className="num mono">{r.restDays ?? 0}</td>
                  <td data-label="Ezamiyyət" className="num mono">{r.tripDays}</td>
                  <td data-label="İcazə" className="num mono">{r.permissionDays}</td>
                  <td data-label="Hesablanan" className="num mono" title={monthsTitle(r)}>
                    {r.monthlySalary == null ? '—' : azn(r.accrued ?? r.monthlySalary)}
                  </td>
                  <td
                    data-label="Çıxılan"
                    className="num mono"
                    style={{ color: r.deduction > 0 ? 'var(--clay)' : undefined }}
                    title={r.monthlySalary == null ? undefined : r.perDay > 0 ? `Gündəlik: ${azn(r.perDay)}` : 'Aylar üzrə gündəlik məbləğ fərqlidir'}
                  >
                    {r.monthlySalary == null ? '—' : azn(r.deduction)}
                  </td>
                  <td data-label="Ödəniləcək" className="num mono" style={{ fontWeight: 700, color: 'var(--c900)' }}>
                    {r.monthlySalary == null ? '—' : azn(r.payable)}
                  </td>
                  {hasSelf && (
                    <td data-label="Öz düzəlişi" className="num mono" style={{ color: r.selfCorrectedDays ? 'var(--clay)' : undefined }}>
                      {r.selfCorrectedDays || ''}
                    </td>
                  )}
                </tr>
              ))}
              {report.rows.length === 0 && (
                <tr>
                  <td colSpan={hasSelf ? 17 : 16} className="muted" style={{ textAlign: 'center', padding: 28 }}>
                    Bu aralıqda məlumat yoxdur
                  </td>
                </tr>
              )}
            </tbody>
            {report.rows.length > 0 && (
              <tfoot>
                <tr>
                  <td colSpan={2}>CƏMİ</td>
                  <td className="num mono">{azn(report.totalMonthlySalary)}</td>
                  {/* Counted, not guessed. The row used to be three cells short of its own headings,
                      which put «Çıxılan» under «Xəstəlik» and «Ödəniləcək» under «Ödənişsiz» — the
                      bottom line of the payroll read as a count of sick days. Empty cells are spelt
                      out one per column so the next added column cannot silently shift it again. */}
                  <td className="num" />{/* Norma */}
                  <td className="num" />{/* İş günü */}
                  <td className="num" />{/* Gəlib */}
                  <td className="num" />{/* Qayıb */}
                  <td className="num" />{/* Məzuniyyət */}
                  <td className="num" />{/* Xəstəlik */}
                  <td className="num" />{/* Ödənişsiz */}
                  <td className="num" />{/* İstirahət */}
                  <td className="num" />{/* Ezamiyyət */}
                  <td className="num" />{/* İcazə */}
                  <td className="num mono">{azn(report.totalAccrued ?? report.totalMonthlySalary)}</td>
                  <td className="num mono">{azn(report.totalDeduction)}</td>
                  <td className="num mono" style={{ fontWeight: 800 }}>{azn(report.totalPayable)}</td>
                  {hasSelf && <td className="num" />}
                </tr>
              </tfoot>
            )}
          </table>
        </div>
      )}
    </div>
  )
}
