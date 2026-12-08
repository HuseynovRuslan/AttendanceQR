import { useEffect, useState } from 'react'
import { Link } from 'react-router-dom'
import { EmployeeLink } from '../../components/EmployeeLink'
import {
  downloadPayrollExcel,
  getMyLocations,
  getPayroll,
  type LocationDto,
  type PayrollReport,
} from '../../api/admin'
import { IconDownload, IconX } from '../../components/icons'
import { formatMoney } from '../../lib/money'

function localDateISO(d: Date): string {
  const p = (n: number) => String(n).padStart(2, '0')
  return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())}`
}
const firstOfMonthISO = () => {
  const d = new Date()
  return localDateISO(new Date(d.getFullYear(), d.getMonth(), 1))
}
const todayISO = () => localDateISO(new Date())

// «1 000,00 ₼»; a dash when the salary isn't set (so we never print a misleading 0 ₼).
function azn(n: number | null | undefined): string {
  if (n == null) return '—'
  return formatMoney(n)
}

export function PayrollPage() {
  const [from, setFrom] = useState(firstOfMonthISO())
  const [to, setTo] = useState(todayISO())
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
  // SEC-003: days resting on a doubtful offline time nobody has checked — a warning beside the pay, never in it.
  const offlinePeople = report?.rows.filter((r) => (r.offlineSuspectDays ?? 0) > 0) ?? []
  const hasOffline = offlinePeople.length > 0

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
          Ödəniləcək = aylıq maaş − gündəlik maaş × (icazəsiz qayıb + ödənişsiz məzuniyyət). Əlavə
          saatlar Excel faylında ayrıca göstərilir, pula çevrilmir.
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

      {hasOffline && report && (
        <div className="fb fb-warn" style={{ marginBottom: 12 }}>
          <span>
            ⚠ {offlinePeople.length} işçinin {report.totalOfflineSuspectDays ?? offlinePeople.reduce((n, r) => n + (r.offlineSuspectDays ?? 0), 0)} günü
            yoxlanılmamış şübhəli oflayn qeydə əsaslanır — vaxt telefonun saatı ilədir. «Ödəniləcək» bu günləri iş günü
            sayır, maaş qaydası dəyişməyib.
            {(report.totalOfflineAtStake ?? 0) > 0 && <> Qeydlər saxta çıxsa, tutulma ən çox {azn(report.totalOfflineAtStake!)} artardı.</>}
            {' '}Ödənişdən əvvəl yoxlayın: <Link to="/admin/problems">«Problemlər» → «Şübhəli oflayn qeydlər»</Link>.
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
                <th className="num">İş günü</th>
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
                <th className="num">Çıxılan</th>
                <th className="num">Ödəniləcək</th>
                {hasSelf && <th className="num" title="İşçinin özü düzəltdiyi günlər">Öz düzəlişi</th>}
                {hasOffline && (
                  <th className="num" title="Yoxlanılmamış şübhəli oflayn qeydi olan günlər. Ödəniləcək məbləğə daxil deyil.">
                    Şübhəli oflayn
                  </th>
                )}
                {hasOffline && (
                  <th className="num" title="Bu günlər ləğv edilsə (Qayıb), tutulma ən çox bu qədər artardı. Ödəniləcək məbləğə daxil deyil.">
                    Təsir, ən çox
                  </th>
                )}
              </tr>
            </thead>
            <tbody>
              {report.rows.map((r) => (
                <tr key={r.employeeId} style={{ opacity: r.monthlySalary == null ? 0.6 : 1 }}>
                  <td data-label="İşçi" style={{ fontWeight: 700, color: 'var(--c900)' }}>
                    <EmployeeLink id={r.employeeId} name={r.employeeName} />
                  </td>
                  <td data-label="Filial">{r.locationName}</td>
                  <td data-label="Aylıq maaş" className="num mono">{azn(r.monthlySalary)}</td>
                  <td data-label="İş günü" className="num mono">{r.scheduledDays}</td>
                  <td data-label="Gəlib" className="num mono">{r.workDays}</td>
                  <td data-label="Qayıb" className="num mono" style={{ color: r.absentDays > 0 ? 'var(--clay)' : undefined }}>
                    {r.absentDays}
                  </td>
                  <td data-label="Məzuniyyət" className="num mono">{r.vacationDays ?? r.leaveDays}</td>
                  <td data-label="Xəstəlik" className="num mono">{r.sickDays ?? 0}</td>
                  <td data-label="Ödənişsiz" className="num mono">{r.unpaidDays ?? 0}</td>
                  <td data-label="İstirahət" className="num mono">{r.restDays ?? 0}</td>
                  <td data-label="Ezamiyyət" className="num mono">{r.tripDays}</td>
                  <td data-label="İcazə" className="num mono">{r.permissionDays}</td>
                  <td data-label="Çıxılan" className="num mono" style={{ color: r.deduction > 0 ? 'var(--clay)' : undefined }}>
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
                  {hasOffline && (
                    <td data-label="Şübhəli oflayn" className="num mono" style={{ color: r.offlineSuspectDays ? 'var(--amber)' : undefined }}>
                      {r.offlineSuspectDays || ''}
                    </td>
                  )}
                  {hasOffline && (
                    <td data-label="Təsir, ən çox" className="num mono" style={{ color: r.offlineAtStake ? 'var(--amber)' : undefined }}>
                      {r.offlineAtStake && r.monthlySalary != null ? azn(r.offlineAtStake) : ''}
                    </td>
                  )}
                </tr>
              ))}
              {report.rows.length === 0 && (
                <tr>
                  <td colSpan={14} className="muted" style={{ textAlign: 'center', padding: 28 }}>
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
                  <td className="num" />{/* İş günü */}
                  <td className="num" />{/* Gəlib */}
                  <td className="num" />{/* Qayıb */}
                  <td className="num" />{/* Məzuniyyət */}
                  <td className="num" />{/* Xəstəlik */}
                  <td className="num" />{/* Ödənişsiz */}
                  <td className="num" />{/* İstirahət */}
                  <td className="num" />{/* Ezamiyyət */}
                  <td className="num" />{/* İcazə */}
                  <td className="num mono">{azn(report.totalDeduction)}</td>
                  <td className="num mono" style={{ fontWeight: 800 }}>{azn(report.totalPayable)}</td>
                </tr>
              </tfoot>
            )}
          </table>
        </div>
      )}
    </div>
  )
}
