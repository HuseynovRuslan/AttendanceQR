import { useEffect, useState } from 'react'
import { EmployeeLink } from '../../components/EmployeeLink'
import {
  downloadReportExcel,
  getMyLocations,
  getSummary,
  type AttendanceReport,
  type LocationDto,
} from '../../api/admin'
import { IconDownload, IconX } from '../../components/icons'
import { fmtHM } from '../../lib/format'
import { companyDate } from '../../lib/att'

// The company's dates: UTC's «today» is still yesterday from 00:00 to 04:00 in Baku (audit P1-C).
const todayIso = () => companyDate()
const daysAgoIso = (n: number) => companyDate(new Date(Date.now() - n * 86_400_000))

// Worked/overtime come as decimal hours (e.g. 0.32 = ~19 min, 8.53 = 8 s 32 dəq). A bare "0.32" reads
// like minutes and confuses everyone — show real "saat/dəq" instead.
export function ReportsPage() {
  const [from, setFrom] = useState(daysAgoIso(29))
  const [to, setTo] = useState(todayIso())
  const [locationId, setLocationId] = useState('')
  const [locations, setLocations] = useState<LocationDto[]>([])
  const [report, setReport] = useState<AttendanceReport | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [loading, setLoading] = useState(false)
  const [exporting, setExporting] = useState(false)
  // Hourly leave's columns: only for a period that has some, whatever the company's switch says today — a leave
  // granted before the module was switched off still counts, and still shows.
  const hasHourly = !!report?.rows.some((r) => (r.hourlyLeaveHours ?? 0) > 0)

  useEffect(() => {
    getMyLocations().then(({ status, data }) => {
      if (status === 200 && Array.isArray(data)) setLocations(data)
    })
  }, [])

  async function load() {
    setError(null)
    setLoading(true)
    setReport(null)
    const { status, data } = await getSummary(from, to, locationId || undefined)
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
      await downloadReportExcel(from, to, locationId || undefined)
    } catch {
      setError('Export alınmadı')
    } finally {
      setExporting(false)
    }
  }

  // SEC-003: the offline columns only for a period that has any — for most companies most months, none.
  const offline = report?.rows.some((r) => (r.offlineDays ?? 0) > 0) ?? false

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
      </div>

      {error && (
        <div className="fb fb-err" style={{ marginBottom: 12 }}>
          <IconX />
          <span>{error}</span>
        </div>
      )}

      {report && (
        <div className="tbl-wrap tbl-center-nums tbl-cards">
          {/* Hourly leave: four columns after the rest, only for a period that has some — the same columns, in the
              same order, as the Excel exported from this screen. «Ümumi saat» stays the hours actually worked. */}
          <table>
            <thead>
              <tr>
                <th>İşçi</th>
                <th>Filial</th>
                <th className="num">İş günləri</th>
                <th className="num">Qayıb</th>
                {/* Split, because this column WAS «Məzuniyyət» and held sick and unpaid leave too —
                    and now that the Excel file names them, a screen that still shows one number
                    would disagree with the file exported from it. */}
                <th className="num">Məzuniyyət</th>
                <th className="num">Xəstəlik</th>
                <th className="num">Ödənişsiz</th>
                {/* İstirahət had no column here at all while the Excel exported from this very screen
                    has one, so a granted rest day was counted nowhere: the row's days did not add up
                    to the period and the two documents disagreed. It is NOT leave — it sits beside
                    them, never inside «Məzuniyyət». */}
                <th className="num">İstirahət</th>
                <th className="num">Ezamiyyət</th>
                <th className="num">İcazə</th>
                <th className="num">Ümumi saat</th>
                <th className="num">Əlavə iş</th>
                <th className="num">Tez çıxma</th>
                <th className="num">Tez gəlmə</th>
                {/* SEC-003: shown only when the period has offline days — the phone's clock wrote those times. */}
                {offline && <th className="num" title="İnternetsiz skan edilib, sonra göndərilib — vaxt telefonun saatı ilədir">Oflayn gün</th>}
                {offline && <th className="num" title="Vaxtı şübhəli, hələ yoxlanılmayıb — «Problemlər» bölməsində">Şübhəli oflayn</th>}
                {hasHourly && (
                  <>
                    <th className="num">Saatlıq icazə</th>
                    <th className="num">Ödənişli icazə</th>
                    <th className="num">Ödənişsiz icazə</th>
                    <th className="num" title="İşlənmiş saat + iş yerində olmadığı ödənişli icazə saatları">Ödənişə hesablanan</th>
                  </>
                )}
              </tr>
            </thead>
            <tbody>
              {report.rows.map((r) => (
                <tr key={r.employeeId}>
                  <td data-label="İşçi" style={{ fontWeight: 700, color: 'var(--c900)' }}><EmployeeLink id={r.employeeId} name={r.employeeName} /></td>
                  <td data-label="Filial">{r.locationName}</td>
                  <td data-label="İş günləri" className="num mono">{r.workDays}</td>
                  <td data-label="Qayıb" className="num mono">{r.absentDays}</td>
                  <td data-label="Məzuniyyət" className="num mono">{r.vacationDays ?? r.leaveDays}</td>
                  <td data-label="Xəstəlik" className="num mono">{r.sickDays ?? 0}</td>
                  <td data-label="Ödənişsiz" className="num mono">{r.unpaidDays ?? 0}</td>
                  <td data-label="İstirahət" className="num mono">{r.restDays ?? 0}</td>
                  <td data-label="Ezamiyyət" className="num mono">{r.tripDays}</td>
                  <td data-label="İcazə" className="num mono">{r.permissionDays}</td>
                  <td data-label="Ümumi saat" className="num mono">{fmtHM(r.totalWorkedHours)}</td>
                  <td data-label="Əlavə iş" className="num mono">{fmtHM(r.overtimeHours)}</td>
                  <td data-label="Tez çıxma" className="num mono">{fmtHM(r.earlyLeaveHours)}</td>
                  <td data-label="Tez gəlmə" className="num mono">{fmtHM(r.earlyArriveHours)}</td>
                  {offline && <td data-label="Oflayn gün" className="num mono">{r.offlineDays ?? 0}</td>}
                  {offline && (
                    <td
                      data-label="Şübhəli oflayn"
                      className="num mono"
                      style={(r.offlineSuspectDays ?? 0) > 0 ? { color: 'var(--amber)', fontWeight: 800 } : undefined}
                    >
                      {(r.offlineSuspectDays ?? 0) > 0 ? `${r.offlineSuspectDays} !` : 0}
                    </td>
                  )}
                  {hasHourly && (
                    <>
                      <td data-label="Saatlıq icazə" className="num mono">{fmtHM(r.hourlyLeaveHours ?? 0)}</td>
                      <td data-label="Ödənişli icazə" className="num mono">{fmtHM(r.paidLeaveHours ?? 0)}</td>
                      <td data-label="Ödənişsiz icazə" className="num mono">{fmtHM(r.unpaidLeaveHours ?? 0)}</td>
                      <td data-label="Ödənişə hesablanan" className="num mono">{fmtHM(r.payableHours ?? r.totalWorkedHours)}</td>
                    </>
                  )}
                </tr>
              ))}
              {report.rows.length === 0 && (
                <tr>
                  <td colSpan={14 + (offline ? 2 : 0) + (hasHourly ? 4 : 0)} className="muted" style={{ textAlign: 'center', padding: 28 }}>
                    Bu aralıqda məlumat yoxdur
                  </td>
                </tr>
              )}
            </tbody>
            {report.rows.length > 0 && (
              <tfoot>
                <tr>
                  <td colSpan={2}>CƏM</td>
                  <td className="num mono">{report.totals.workDays}</td>
                  <td className="num mono">{report.totals.absentDays}</td>
                  {/* Every cell below answers the SAME question as the column above it. It did not:
                      the row was two cells short, so from «Xəstəlik» rightwards each total sat under
                      the wrong heading — the sick-leave figure was really the Ezamiyyət count, and
                      «Ezamiyyət» showed total worked HOURS. And «Məzuniyyət» summed leaveDays
                      (annual + sick + unpaid) over a column that prints annual leave alone, so the
                      total openly disagreed with the numbers above it. */}
                  <td className="num mono">{report.totals.vacationDays ?? report.totals.leaveDays}</td>
                  <td className="num mono">{report.totals.sickDays ?? 0}</td>
                  <td className="num mono">{report.totals.unpaidDays ?? 0}</td>
                  <td className="num mono">{report.totals.restDays ?? 0}</td>
                  <td className="num mono">{report.totals.tripDays}</td>
                  <td className="num mono">{report.totals.permissionDays}</td>
                  <td className="num mono">{fmtHM(report.totals.totalWorkedHours)}</td>
                  <td className="num mono">{fmtHM(report.totals.overtimeHours)}</td>
                  <td className="num mono">{fmtHM(report.totals.earlyLeaveHours)}</td>
                  <td className="num mono">{fmtHM(report.totals.earlyArriveHours)}</td>
                  {offline && <td className="num mono">{report.rows.reduce((n, r) => n + (r.offlineDays ?? 0), 0)}</td>}
                  {offline && <td className="num mono">{report.rows.reduce((n, r) => n + (r.offlineSuspectDays ?? 0), 0)}</td>}
                  {hasHourly && (
                    <>
                      <td className="num mono">{fmtHM(report.totals.hourlyLeaveHours ?? 0)}</td>
                      <td className="num mono">{fmtHM(report.totals.paidLeaveHours ?? 0)}</td>
                      <td className="num mono">{fmtHM(report.totals.unpaidLeaveHours ?? 0)}</td>
                      <td className="num mono">{fmtHM(report.totals.payableHours ?? report.totals.totalWorkedHours)}</td>
                    </>
                  )}
                </tr>
              </tfoot>
            )}
          </table>
        </div>
      )}
    </div>
  )
}
