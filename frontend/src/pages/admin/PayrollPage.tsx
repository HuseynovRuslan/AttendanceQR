import { useEffect, useState } from 'react'
import { Link } from 'react-router-dom'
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
import { companyDate, companyMonthStart } from '../../lib/att'
import { fmtDate } from '../../lib/format'
import { formatMoney } from '../../lib/money'
import {
  absentCell,
  actualPeriodText,
  hasForecast,
  isEmploymentUnknown,
  isHireDateUnknown,
  isOtherBranch,
  isPayrollWarning,
  monthBounds,
  monthsSpanned,
  payrollNoteText,
  pendingDecisionCount,
  unknownEmploymentCount,
  unpaidCell,
} from '../../lib/payrollNotes'
import { fmtHM } from '../../lib/format'

type Range = { from: string; to: string }

// The page opens on the 1st of the company's month to today: the salary EARNED so far — the owner's decision in the
// review of the DAT-002/003 fix. The whole month is a choice of its own («Tam ay — proqnozla»), and even then the
// money in the table stops at today: the days still to come are a forecast, shown in a section of its own and never
// added to the figures an accountant pays from.
function monthToDate(now = new Date()): Range {
  return { from: companyMonthStart(now), to: companyDate(now) }
}
function wholeMonth(now = new Date()): Range {
  return monthBounds(companyMonthStart(now))
}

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
  const [from, setFrom] = useState(() => monthToDate().from)
  const [to, setTo] = useState(() => monthToDate().to)
  const [locationId, setLocationId] = useState('')
  const [locations, setLocations] = useState<LocationDto[]>([])
  const [report, setReport] = useState<PayrollReport | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [loading, setLoading] = useState(false)
  const [exporting, setExporting] = useState(false)
  const [onlyUnknown, setOnlyUnknown] = useState(false)
  /** The branch the shown report was loaded for ('' = all) — the select may have been changed since. */
  const [loadedLocationId, setLoadedLocationId] = useState('')

  useEffect(() => {
    getMyLocations().then(({ status, data }) => {
      if (status === 200 && Array.isArray(data)) setLocations(data)
    })
  }, [])

  async function load(range: Range = { from, to }) {
    setError(null)
    setLoading(true)
    setReport(null)
    const { status, data } = await getPayroll(range.from, range.to, locationId || undefined)
    if (status === 200 && data && 'rows' in data) {
      setReport(data)
      setLoadedLocationId(locationId)
    } else if (status === 403) setError('İcazəniz yoxdur')
    // InvalidRange: the end before the start, or more than a year.
    else if (status === 400) setError('Tarix aralığı yanlışdır: son tarix başlanğıcdan əvvəl ola bilməz, aralıq ən çox 1 il ola bilər')
    else setError('Hesabat yüklənmədi')
    setLoading(false)
  }

  // eslint-disable-next-line react-hooks/exhaustive-deps
  useEffect(() => {
    void load()
  }, [])

  /** A preset period: set the inputs and load it at once. */
  function pick(range: Range) {
    setFrom(range.from)
    setTo(range.to)
    void load(range)
  }
  const mtd = monthToDate()
  const whole = wholeMonth()
  const isMtd = from === mtd.from && to === mtd.to
  const isWhole = from === whole.from && to === whole.to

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
  // Lines paid on an employment period nobody entered — said above the table, never guessed.
  const unknownCount = report ? unknownEmploymentCount(report.rows) : 0
  // RQ-07: of those, the lines with no hire date — counted from the period's start; and the ones whose account came
  // alive, or who first turned up, inside the period (a likely new hire). Over several months, a person who started in
  // the last one is paid the months before too: said, never guessed into a date.
  const noHireCount = report?.rows.filter((r) => r.notes?.some(isHireDateUnknown)).length ?? 0
  const startedInsideCount = report?.rows.filter((r) => r.notes?.includes('NoHireDate')).length ?? 0
  const noLeaveCount = report?.rows.filter((r) => r.notes?.includes('NoTerminationDate')).length ?? 0
  const periodMonths = report ? monthsSpanned(report.from, report.to) : 1
  // AUD-05: lines with kept scans or set-aside records nobody has decided yet — a warning beside the pay, never in it,
  // and it blocks nothing: the export and the final label work as before.
  const pendingRows = report?.rows.filter((r) => pendingDecisionCount(r) > 0) ?? []
  const hasPending = pendingRows.length > 0
  const pendingTotal = report?.totalPendingDecisions ?? pendingRows.reduce((n, r) => n + pendingDecisionCount(r), 0)
  const rows = report
    ? onlyUnknown && unknownCount > 0
      ? report.rows.filter((r) => r.notes?.some(isEmploymentUnknown))
      : report.rows
    : []
  const periodText = report ? actualPeriodText(report) : null
  // Decision list Q-12, counted by the server in ANY scope — a picked branch, or a manager's «Hamısı», which reaches
  // only their own branches: lines with days whose row is at a branch outside this report. The line pays those days all
  // the same (a working day with no row here is paid), so the same salary stands in that branch's table too.
  const otherBranchRows = report?.rows.filter(isOtherBranch) ?? []
  // The earlier, coarser hint: one branch asked for, and lines with working days that have no row in it. It yields to
  // the counted warning above, and still speaks for a backend that cannot count (no `otherBranchDays`).
  const branchGaps =
    !!report && otherBranchRows.length === 0 && loadedLocationId !== '' && report.rows.some((r) => (r.missingDayRows ?? 0) > 0)
  // Hourly leave — only for a period that has some. Its unpaid hours are already inside «Çıxılan»; the note under the
  // table says so, as the Excel does, or they get deducted twice by hand.
  const hasHourly = !!report?.rows.some((r) => (r.hourlyLeaveHours ?? 0) > 0)

  return (
    <div>
      <div className="card card-pad" style={{ marginBottom: 16 }}>
        <div className="seg" role="group" aria-label="Dövr" style={{ maxWidth: 460, marginBottom: 12 }}>
          <button type="button" className="seg-btn" aria-pressed={isMtd} disabled={loading} onClick={() => pick(mtd)}>
            Bu ay — bu günə qədər
          </button>
          <button type="button" className="seg-btn" aria-pressed={isWhole} disabled={loading} onClick={() => pick(whole)}>
            Tam ay — proqnozla
          </button>
        </div>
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
          <button className="btn btn-primary" onClick={() => void load()} disabled={loading}>
            {loading ? 'Yüklənir…' : 'Yüklə'}
          </button>
          <button className="btn" onClick={onExport} disabled={exporting || !report}>
            <IconDownload />
            {exporting ? 'Hazırlanır…' : 'Excel export'}
          </button>
        </div>
        <p style={{ fontSize: 12, color: 'var(--c500)', marginTop: 10, marginBottom: 0 }}>
          Ödəniləcək = hesablanan − çıxılan. Yalnız bu günə qədər olan günlər hesablanır: dövr bu gündən sonraya
          uzanırsa, qalan günlər üçün proqnoz cədvəlin altında ayrıca göstərilir və məbləğlərə qarışmır.
          Hesablanan = aylıq maaş × ödənilən iş günü ÷ norma; tam ay üçün aylıq maaşın özü. Ayın ortasında işə
          başlayan və ya işdən çıxan işçiyə əmək müddətinə düşən iş günləri ödənilir (işçi kartındakı «Əmək müddəti»
          tarixlərinə görə). Çıxılan = aylıq maaş × (icazəsiz qayıb + ödənişsiz məzuniyyətin iş günləri) ÷ norma;
          norma — ayın iş günləri, işçinin öz qrafikinə görə, bayramlar çıxılmaqla. Ödənişsiz məzuniyyətə düşən
          istirahət və bayram günləri tutulmur. Hər məbləğ ayın 1-dən yığılan günlər üzrə bir dəfə qəpiyə
          yuvarlaqlaşdırılır: tam işlənmiş ay maaşın özüdür. Ayı hissələrlə (məs. avans 1–15, qalıq 16–31) ayrıca
          hesablayanda hissələrin cəmi tam aydan fərqlənə bilər — hissənin bütün iş günləri tutulanda 1 qəpik, iş günü
          olmayan gündə «Qayıb» olanda daha çox; yekun ödənişi tam ay hesabatı ilə yoxlayın. Bir neçə ayı əhatə edən
          aralıqda hər ay öz norması ilə ayrıca hesablanıb toplanır. Əlavə saatlar Excel faylında ayrıca göstərilir,
          pula çevrilmir.
        </p>
      </div>

      {error && (
        <div className="fb fb-err" style={{ marginBottom: 12 }}>
          <IconX />
          <span>{error}</span>
        </div>
      )}

      {/* Item 4 of 08.12.2026 (decision list Q-12): which report the final pay is read from — said on every payroll,
          before anything else. The company-level «Hamısı» is the final one; every other is a branch view. A label only:
          no figure on the page changes with it. A backend that does not say is read by the old signs. */}
      {report && (
        (report.finalPayroll ?? (report.partialScope === false && loadedLocationId === '')) ? (
          <div className="fb fb-ok" role="status" data-testid="payroll-final" style={{ marginBottom: 12 }}>
            <span>
              <b>Yekun maaş hesabatı</b> — şirkət üzrə, bütün filiallar («Hamısı»). Yekun ödəniş bu hesabatdan aparılır.
            </span>
          </div>
        ) : (
          <div className="fb fb-err" role="alert" data-testid="payroll-branch-view" style={{ marginBottom: 12 }}>
            <span>
              <b>Filial üzrə baxış — yekun ödəniş deyil.</b> Yekun maaş yalnız şirkət üzrə «Hamısı» hesabatından (filial
              seçilmədən) müəyyən edilir. Bu cədvəli ödəniş üçün istifadə etməyin və filial cədvəllərini toplamayın — eyni
              işçinin maaşı iki dəfə sayıla bilər.
            </span>
          </div>
        )
      )}

      {/* Decision list Q-12: the same salary in two branches' tables. First among the warnings — it is the one that
          pays a person twice. */}
      {otherBranchRows.length > 0 && report && (
        <div className="fb fb-err" role="alert" data-testid="other-branch-warning" style={{ marginBottom: 12 }}>
          <span>
            <b>Diqqət: {otherBranchRows.length} işçinin maaşı başqa filialın cədvəlində də hesablanır.</b>{' '}
            {loadedLocationId !== ''
              ? 'Hesabat bir filial üzrə açılıb — şirkət üzrə ümumi hesabat deyil. '
              : report.partialScope
                ? 'Bu hesabat yalnız sizə açıq olan filialları əhatə edir — şirkət üzrə ümumi hesabat deyil. '
                : ''}
            Bu işçilərin dövrdə başqa filialda qeydə alınmış günləri var, bu cədvəl isə o günləri də ödəyir. Ona görə eyni
            maaş hər iki filialın cədvəlində tam görünür. Bu işçilərin maaşını yalnız şirkət üzrə ümumi hesabatdan (bütün
            filiallar) ödəyin; filial cədvəllərini toplasanız, maaş iki dəfə ödənilər. Belə sətirlər aşağıda «Başqa
            filialda da» nişanı ilə qeyd olunub.
          </span>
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

      {/* What the money covers: a period running past today is counted only up to today. */}
      {periodText && (
        <div className="fb fb-info" style={{ marginBottom: 12 }}>
          <span>{periodText}</span>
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

      {/* AUD-05: what still waits for somebody's decision. The money is priced as the days stand now; a decision
          rebuilds the day. A warning only — nothing is blocked. The same words as the sheet's row 4. */}
      {hasPending && (
        <div className="fb fb-warn" role="alert" data-testid="pending-decisions-warning" style={{ marginBottom: 12 }}>
          <span>
            <b>Diqqət: {pendingRows.length} işçi üzrə gözləyən qərar var</b> ({pendingTotal} qərar: saxlanılmış skan və ya
            yoxlama gözləyən qeyd) — yekun ödənişdən əvvəl yoxlayın. Qərar veriləndə həmin gün yenidən hesablanır və
            «Ödəniləcək» dəyişə bilər; maaş qaydası dəyişməyib. Qərarlar:{' '}
            <Link to="/admin/problems">«Problemlər» → «Saxlanılmış skanlar» və «Yoxlama gözləyən qeydlər»</Link>.
          </span>
        </div>
      )}

      {branchGaps && (
        <div className="fb fb-warn" style={{ marginBottom: 12 }}>
          <span>
            <b>Filial seçilib.</b> Bəzi sətirlərdə bu filialda davamiyyət qeydi olmayan iş günləri var və onlar ödənilir.
            Ay ərzində başqa filiala keçmiş işçinin o biri filialdakı günləri də belə sayılır — onun maaşı hər iki
            filialın hesabatında tam görünə bilər. Ödənişdən əvvəl maaşı «Hamısı» ilə yoxlayın.
          </span>
        </div>
      )}

      {unknownCount > 0 && (
        <div className="fb fb-warn" style={{ marginBottom: 12, alignItems: 'flex-start' }}>
          <span style={{ flex: 1 }} data-testid="employment-unknown-warning">
            <b>Diqqət: {unknownCount} işçinin əmək müddəti məlum deyil.</b> Bu sətirlər fərziyyə ilə hesablanıb.{' '}
            {noHireCount > 0 && (
              <>
                <b>{noHireCount} işçinin işə qəbul tarixi qeyd olunmayıb</b> — dövrün əvvəlindən ({fmtDate(report!.from)})
                işləmiş sayılır
                {startedInsideCount > 0 && (
                  <>
                    ; o cümlədən {startedInsideCount} nəfərin hesabı dövrün ortasında aktivləşib və ya ilk davamiyyəti
                    dövrün ortasındadır — yeni işçi ola bilər
                  </>
                )}
                .{' '}
              </>
            )}
            {noHireCount > 0 && periodMonths > 1 && (
              <>
                <b>Dövr {periodMonths} ayı əhatə edir:</b> işə qəbul tarixi olmayan işçi sonrakı ayda işə başlayıbsa,
                əvvəlki aylar da ödənilir.{' '}
              </>
            )}
            {noLeaveCount > 0 && (
              <>{noLeaveCount} deaktiv hesabın işdən çıxma tarixi yoxdur — dövrün sonuna qədər işləmiş sayılır. </>
            )}
            Tarixlər avtomatik təxmin edilmir — yoxlayın və işçi profilindəki «Əmək müddəti» kartında daxil edin.
          </span>
          <label style={{ display: 'flex', alignItems: 'center', gap: 6, whiteSpace: 'nowrap', fontSize: 13 }}>
            <input type="checkbox" checked={onlyUnknown} onChange={(e) => setOnlyUnknown(e.target.checked)} />
            Yalnız bunları göstər
          </label>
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
                <th className="num" title="Ödənilən iş günləri — seçilmiş aralıqda, əmək müddəti daxilində və bu günə qədər">İş günü</th>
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
                <th className="num" title="Bu günə qədər qazanılan maaş — proqnoz daxil deyil">Hesablanan</th>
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
                {hasPending && (
                  <th className="num" title="Qərar verilməmiş saxlanılmış skan və yoxlama gözləyən qeyd («Problemlər»). Ödəniləcək günlərin indiki vəziyyəti ilə hesablanıb; qərar veriləndə gün yenidən hesablanır.">
                    Gözləyən qərar
                  </th>
                )}
                {hasHourly && <th className="num">Saatlıq icazə</th>}
                {hasHourly && <th className="num" title="«Çıxılan» məbləğinə artıq daxildir">Ödənişsiz icazə *</th>}
              </tr>
            </thead>
            <tbody>
              {rows.map((r) => (
                // Decision list Q-12: a salary another branch's table counts too is marked where the eye goes when
                // paying — the name and the amount.
                <tr
                  key={r.employeeId}
                  data-other-branch={isOtherBranch(r) ? 'true' : undefined}
                  style={{ opacity: r.monthlySalary == null ? 0.6 : 1 }}
                >
                  <td
                    data-label="İşçi"
                    style={{
                      fontWeight: 700,
                      color: 'var(--c900)',
                      boxShadow: isOtherBranch(r) ? 'inset 3px 0 0 var(--clay)' : undefined,
                    }}
                  >
                    <EmployeeLink id={r.employeeId} name={r.employeeName} />
                    {isOtherBranch(r) && (
                      <span
                        className="badge b-absent"
                        style={{ marginLeft: 6 }}
                        title="Bu işçinin maaşı başqa filialın cədvəlində də hesablanır — yalnız şirkət üzrə ümumi hesabatdan ödəyin"
                      >
                        Başqa filialda da
                      </span>
                    )}
                    {(r.hireDate || r.terminationDate || r.notes?.some(isHireDateUnknown)) && (
                      <div className="muted" style={{ fontSize: 11.5, fontWeight: 400, marginTop: 2 }}>
                        {r.hireDate && <>İşə qəbul: {fmtDate(r.hireDate)}</>}
                        {/* RQ-07: where the date would stand, said — not left blank; the date is never guessed. */}
                        {!r.hireDate && r.notes?.some(isHireDateUnknown) && (
                          <span data-testid="hire-date-missing" style={{ color: 'var(--clay)', fontWeight: 600 }}>
                            İşə qəbul: qeyd olunmayıb
                          </span>
                        )}
                        {(r.hireDate || r.notes?.some(isHireDateUnknown)) && r.terminationDate && ' · '}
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
                        {payrollNoteText(code, r)}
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
                    title={r.monthlySalary == null ? undefined : r.perDay > 0 ? `Gündəlik (məlumat üçün): ${azn(r.perDay)}` : 'Aylar üzrə gündəlik məbləğ fərqlidir'}
                  >
                    {r.monthlySalary == null ? '—' : azn(r.deduction)}
                  </td>
                  <td
                    data-label="Ödəniləcək"
                    className="num mono"
                    style={{ fontWeight: 700, color: isOtherBranch(r) ? 'var(--clay)' : 'var(--c900)' }}
                    title={isOtherBranch(r) ? 'Bu məbləğ başqa filialın cədvəlində də var — yalnız şirkət üzrə ümumi hesabatdan ödəyin' : undefined}
                  >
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
                  {hasPending && (
                    <td data-label="Gözləyən qərar" className="num mono" style={{ color: pendingDecisionCount(r) ? 'var(--amber)' : undefined }}>
                      {pendingDecisionCount(r) || ''}
                    </td>
                  )}
                  {hasHourly && <td data-label="Saatlıq icazə" className="num mono">{fmtHM(r.hourlyLeaveHours ?? 0)}</td>}
                  {hasHourly && <td data-label="Ödənişsiz icazə" className="num mono">{fmtHM(r.unpaidLeaveHours ?? 0)}</td>}
                </tr>
              ))}
              {rows.length === 0 && (
                <tr>
                  <td colSpan={16 + (hasSelf ? 1 : 0) + (hasOffline ? 2 : 0) + (hasPending ? 1 : 0) + (hasHourly ? 2 : 0)} className="muted" style={{ textAlign: 'center', padding: 28 }}>
                    Bu aralıqda məlumat yoxdur
                  </td>
                </tr>
              )}
            </tbody>
            {/* The totals are the report's: with «Yalnız bunları göstər» on they still count every line. */}
            {report.rows.length > 0 && !onlyUnknown && (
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
                  {hasOffline && <td className="num" />}{/* Şübhəli oflayn */}
                  {hasOffline && <td className="num" />}{/* Təsir, ən çox */}
                  {hasPending && <td className="num mono" data-testid="pending-decisions-total">{pendingTotal}</td>}
                  {hasHourly && <td className="num mono">{fmtHM(report.rows.reduce((t, r) => t + (r.hourlyLeaveHours ?? 0), 0))}</td>}
                  {hasHourly && <td className="num mono">{fmtHM(report.rows.reduce((t, r) => t + (r.unpaidLeaveHours ?? 0), 0))}</td>}
                </tr>
              </tfoot>
            )}
          </table>
        </div>
      )}
      {hasHourly && (
        <p className="muted" style={{ fontSize: 12, marginTop: 8 }}>
          * Ödənişsiz saatlıq icazə «Çıxılan» məbləğinə artıq daxildir — hər gün öz növbəsinin uzunluğuna nisbətdə.
        </p>
      )}

      {report && hasForecast(report) && <PayrollForecast report={report} rows={rows} onlyUnknown={onlyUnknown} />}
    </div>
  )
}

/**
 * The forecast, in a section of its own and titled as one — the screen's copy of the workbook's «Proqnoz» sheet: what
 * each line comes to over the whole period if every remaining working day is paid, less unpaid leave already on record
 * for them. Beside the money earned so far, never in it.
 */
function PayrollForecast({ report, rows, onlyUnknown }: { report: PayrollReport; rows: PayrollRow[]; onlyUnknown: boolean }) {
  return (
    <div className="card card-pad" style={{ marginTop: 20, borderStyle: 'dashed' }}>
      <div className="card-title">Proqnoz — faktiki hesablama deyil</div>
      <p className="muted" style={{ fontSize: 12, marginTop: 0 }}>
        Qalan günlər: {fmtDate(report.forecastFrom!)} — {fmtDate(report.to)}. «Proqnoz (bütün dövr)» məbləğləri bütün
        dövr üçündür ({fmtDate(report.from)} — {fmtDate(report.to)}): faktiki məbləğ və qalan günlər birlikdə. Onları
        faktiki məbləğlə toplamayın və yuxarıdakı cədvələ əlavə etməyin — ödəniş faktiki məbləğlərə görə aparılır.
        Fərziyyə: qalan iş günlərinin hamısı işlənəcək və ödəniləcək; qeydə alınmış ödənişsiz məzuniyyət çıxılır.
        Gələcək qayıb, xəstəlik, yeni məzuniyyət və qrafik dəyişikliyi nəzərə alınmayıb. Yalnız dövrdə artıq
        davamiyyət qeydi olan işçilər daxildir — qalan günlərdə işə başlayacaq işçi burada yoxdur.
      </p>
      <div className="tbl-wrap tbl-center-nums tbl-cards">
        <table>
          <thead>
            <tr>
              <th>İşçi</th>
              <th>Filial</th>
              <th className="num">Aylıq maaş</th>
              <th className="num">Faktiki ödəniləcək (bu günə qədər)</th>
              <th className="num" title="Bu gündən sonra, dövr və əmək müddəti daxilində qalan iş günləri">Qalan iş günü</th>
              <th className="num" title="Qalan iş günlərindən qeydə alınmış ödənişsiz məzuniyyətə düşənlər">o cümlədən ödənişsiz</th>
              <th className="num">Proqnoz (bütün dövr): hesablanan</th>
              <th className="num">Proqnoz (bütün dövr): çıxılan</th>
              <th className="num">Proqnoz (bütün dövr): ödəniləcək</th>
            </tr>
          </thead>
          <tbody>
            {rows.map((r) => (
              <tr key={r.employeeId} style={{ opacity: r.monthlySalary == null ? 0.6 : 1 }}>
                <td data-label="İşçi" style={{ fontWeight: 700, color: 'var(--c900)' }}>
                  <EmployeeLink id={r.employeeId} name={r.employeeName} />
                </td>
                <td data-label="Filial">{r.locationName}</td>
                <td data-label="Aylıq maaş" className="num mono">{azn(r.monthlySalary)}</td>
                <td data-label="Faktiki ödəniləcək" className="num mono">
                  {r.monthlySalary == null ? '—' : azn(r.payable)}
                </td>
                <td data-label="Qalan iş günü" className="num mono">{r.forecastDays ?? 0}</td>
                <td data-label="o cümlədən ödənişsiz" className="num mono">{r.forecastUnpaidDays ?? 0}</td>
                <td data-label="Proqnoz (bütün dövr): hesablanan" className="num mono" style={{ fontStyle: 'italic' }}>
                  {azn(r.forecastAccrued)}
                </td>
                <td data-label="Proqnoz (bütün dövr): çıxılan" className="num mono" style={{ fontStyle: 'italic' }}>
                  {azn(r.forecastDeduction)}
                </td>
                <td data-label="Proqnoz (bütün dövr): ödəniləcək" className="num mono" style={{ fontStyle: 'italic', fontWeight: 700 }}>
                  {azn(r.forecastPayable)}
                </td>
              </tr>
            ))}
          </tbody>
          {report.rows.length > 0 && !onlyUnknown && (
            <tfoot>
              <tr>
                <td colSpan={2}>CƏMİ</td>
                <td className="num mono">{azn(report.totalMonthlySalary)}</td>
                <td className="num mono">{azn(report.totalPayable)}</td>
                <td className="num" />{/* Qalan iş günü */}
                <td className="num" />{/* o cümlədən ödənişsiz */}
                <td className="num mono" style={{ fontStyle: 'italic' }}>{azn(report.totalForecastAccrued)}</td>
                <td className="num mono" style={{ fontStyle: 'italic' }}>{azn(report.totalForecastDeduction)}</td>
                <td className="num mono" style={{ fontStyle: 'italic', fontWeight: 800 }}>{azn(report.totalForecastPayable)}</td>
              </tr>
            </tfoot>
          )}
        </table>
      </div>
    </div>
  )
}
