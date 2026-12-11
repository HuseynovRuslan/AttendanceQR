import { useEffect, useState } from 'react'
import { EmployeeLink } from '../../components/EmployeeLink'
import { CORRECTION_ERROR, correctionError, useCorrectionReason } from '../../components/CorrectionReason'
import {
  fetchKeptScanPhoto, getKeptScans, resolveKeptScan, type KeptScanOutcome, type KeptScanRow,
} from '../../api/attendance'
import { useHolds } from '../../auth/AccessContext'
import { fmtDate, fmtDateTime, fromCompanyInputValue, toCompanyInputValue } from '../../lib/format'

/** The label of «this was the arrival; the arrival on the books was the exit» (AUD-14). */
const CHECK_IN_AND_OUT_LABEL = 'Gəliş idi — qeyddəki giriş çıxışdır'

/** The refusals only this card's decisions get, on top of every correction's. */
const KEPT_ERROR: Record<string, string> = {
  ...CORRECTION_ERROR,
  RecordNotOpen: 'Qeydin çıxışı artıq yazılıb — onun girişi həqiqi gəlişdir. Başqa qərar seçin.',
  ScanNotBeforeArrival: 'Skan qeyddəki girişdən əvvəl deyil — o qeydin gəlişi ola bilməz.',
}

/** Why the scan path kept it, in the admin's words — what it could not decide, and what is likely. */
export function keptWhy(r: KeptScanRow): string {
  switch (r.reason) {
    case 'AfterDayClosed':
      return 'Günün bütün blokları artıq bağlanmışdı. Səhv təkrar skan ola bilər, işə qayıdış da ola bilər.'
    case 'InsideDay':
      return 'Oflayn skanın vaxtı günün artıq yazılmış saatlarının içinə düşür — yeni blok açılsaydı, saatlar iki dəfə sayılardı.'
    case 'AfterNightClosed':
      return 'Gecə növbəsi bu səhər artıq bağlanmışdı — bu, ondan sonrakı səhər skanıdır.'
    case 'OutOfOrder':
      return 'Oflayn skan qeyddəki girişdən ƏVVƏL edilib — bu, ya həmin qeydin əsl gəlişidir, ya da ondan əvvəlki ayrıca blok.'
    case 'EarlyExitUnconfirmed':
      return 'Girişdən az sonra oflayn skan; işçi «çıxıram» təsdiqləməyib. Qeyd açıq qalıb — real çıxış idisə, «Çıxış et».'
    case 'LongSessionUnanswered':
      return 'Elastik qrafik: uzun açıq sessiya üzərində oflayn skan — sessiyanın sonu, ya yeni gəliş?'
    case 'ForgottenCheckOutToday':
      return 'Elastik qrafik: işçi «yeni gəliş» dedi, amma bu günün sessiyası açıq qalıb. Əvvəl həmin sessiyanın çıxışını yazın.'
    case 'DeferredAgain':
      return 'Uzun açıq qeyd üçün növbəti çıxış skanı. İlk təklif «Yoxlama gözləyən qeydlər»dədir.'
    case 'CheckOutDeferred':
      return 'Təxirə salınmış çıxışın ilk skanı. Vaxtı «Yoxlama gözləyən qeydlər»də təklif olunub — şəkli və GPS-i buradadır.'
    case 'TooSoonAfterArrival':
      return 'Girişdən 5 dəqiqə ərzində skan — çıxış sayılmadı. Təkrar toxunuş ola bilər; real çıxış idisə, «Çıxış et».'
    case 'ClockAhead':
      return 'Telefonun saatı irəli idi (vaxt təxminidir) — skanın vaxtı serverin saatından qabaqda idi. Vaxtı yoxlayıb qərar verin.'
  }
}

/** The stretch it was judged against, as it stands now. */
function relatedText(r: KeptScanRow): string {
  const rel = r.related
  if (!rel) return '—'
  const span = `${rel.checkInAtUtc ? fmtDateTime(rel.checkInAtUtc) : '—'} → ${rel.checkOutAtUtc ? fmtDateTime(rel.checkOutAtUtc) : 'açıq'}`
  return rel.voided ? `${span} (ləğv edilib)` : span
}

/**
 * What «Gəliş idi — qeyddəki giriş çıxışdır» will write, said before it is written: one stretch from the scan to the
 * recorded arrival. On the same day the open record itself gets those times; when the scan is on the evening before the
 * open record's day (a night), the stretch is written on the scan's day and the morning's record is voided.
 */
function checkInAndOutText(r: KeptScanRow): string {
  const rel = r.related
  if (!rel?.checkInAtUtc) return ''
  const span = `giriş ${fmtDateTime(r.scanAtUtc)}, çıxış ${fmtDateTime(rel.checkInAtUtc)}`
  return r.attendanceDate < rel.attendanceDate
    ? `${r.employeeName}: ${fmtDate(r.attendanceDate)} gününə blok yazılacaq — ${span}. `
      + `${fmtDate(rel.attendanceDate)} tarixli açıq qeyd ləğv ediləcək (onun girişi bu blokun çıxışıdır).`
    : `${r.employeeName}, ${fmtDate(rel.attendanceDate)}: qeyd belə olacaq — ${span}.`
}

/**
 * «Saxlanılmış skanlar» — real scans the system could not decide by itself (08.12.2026, the owner's rule: no real scan is
 * lost in silence). Each was KEPT as it came — its time, branch, GPS, offline marks and selfie — instead of being refused
 * or dropped by the phone as «already recorded». Nothing on the attendance changed. A person decides each one, with a
 * reason, and the server holds every resulting time to the same limits as a hand-typed one. Hidden when empty.
 */
export function KeptScansCard() {
  const [rows, setRows] = useState<KeptScanRow[]>([])
  const [exits, setExits] = useState<Record<string, string>>({})
  const [photos, setPhotos] = useState<Record<string, string | null>>({})
  const [busy, setBusy] = useState<string | null>(null)
  const [message, setMessage] = useState<string | null>(null)
  const correction = useCorrectionReason()
  // A selfie is its own right, as on the ordinary attendance screens (TodayPage, the person's card): in Enforced a
  // timekeeper or an observer follows the day without the face. The server says the same per row (hasPhoto) and refuses
  // the photo itself to anybody else.
  const mayViewPhotos = useHolds('attendance.photos.view', true)

  async function load() {
    const { status, data } = await getKeptScans()
    if (status === 200 && Array.isArray(data)) setRows(data)
  }

  useEffect(() => {
    void load()
  }, [])

  // The object URLs made for the selfies go with the card.
  useEffect(() => () => {
    for (const url of Object.values(photos)) if (url) URL.revokeObjectURL(url)
  }, [photos])

  async function showPhoto(r: KeptScanRow) {
    const blob = await fetchKeptScanPhoto(r.keptScanId)
    setPhotos((prev) => ({ ...prev, [r.keptScanId]: blob ? URL.createObjectURL(blob) : null }))
  }

  async function decide(r: KeptScanRow, outcome: KeptScanOutcome) {
    let exit: string | undefined
    if (outcome === 'NewStretch' && exits[r.keptScanId]) exit = fromCompanyInputValue(exits[r.keptScanId])
    const day = fmtDate(r.related?.attendanceDate ?? r.attendanceDate)
    const reason = await correction.ask({
      title: outcome === 'Dismiss' ? 'Skanı rədd et'
        : outcome === 'CheckIn' ? 'Giriş vaxtı kimi yaz'
        : outcome === 'CheckOut' ? 'Çıxış vaxtı kimi yaz'
        : outcome === 'CheckInAndOut' ? CHECK_IN_AND_OUT_LABEL
        : 'Yeni blok yarat',
      detail: outcome === 'Dismiss'
        ? `${r.employeeName}, ${fmtDateTime(r.scanAtUtc)}: bu skan davamiyyətdə heç nəyi dəyişməyəcək.`
        : outcome === 'CheckIn'
          ? `${r.employeeName}, ${day}: girişi ${fmtDateTime(r.scanAtUtc)} kimi yazılsın?`
          : outcome === 'CheckOut'
            ? `${r.employeeName}, ${day}: çıxışı ${fmtDateTime(r.scanAtUtc)} kimi yazılsın?`
            : outcome === 'CheckInAndOut'
              ? checkInAndOutText(r)
              : `${r.employeeName}, ${fmtDate(r.attendanceDate)}: yeni blok — giriş ${fmtDateTime(r.scanAtUtc)}, `
                + (exit ? `çıxış ${fmtDateTime(exit)}.` : 'çıxış növbəti skanla yazılacaq.'),
      confirmLabel: 'Təsdiq et',
      cancelLabel: 'Geri qayıt',
    })
    if (reason === null) return
    setBusy(r.keptScanId)
    setMessage(null)
    const res = await resolveKeptScan(r.keptScanId, outcome, reason, exit)
    setBusy(null)
    if (res.status === 200) {
      setRows((prev) => prev.filter((x) => x.keptScanId !== r.keptScanId))
      return
    }
    setMessage(correctionError(res.data, 'Alınmadı, yenidən cəhd edin.', KEPT_ERROR))
    const code = (res.data as { error?: string } | null)?.error
    if (code === 'AlreadyResolved' || code === 'KeptScanNotFound' || code === 'RecordNotOpen') void load()
  }

  if (rows.length === 0) return null

  return (
    <>
      {correction.dialog}
      <div className="card" style={{ marginBottom: 16, padding: 16, borderLeft: '3px solid var(--amber)' }}>
        <div style={{ fontWeight: 800, color: 'var(--c900)', marginBottom: 4 }}>
          📥 Saxlanılmış skanlar — {rows.length}
        </div>
        <div className="muted" style={{ fontSize: 12.5, marginBottom: 10 }}>
          Sistem bu skanları özü yaza bilmədi və itirmədi: hər biri olduğu kimi saxlanılıb (vaxt, filial, GPS, şəkil).
          Davamiyyət dəyişməyib. Hər birinə qərar verin — vaxtlar əl ilə yazılan vaxtla eyni qaydalarla yoxlanılır.
          «Yeni blok» üçün çıxış vaxtını yazın; yalnız bu gün, işçi hələ işdədirsə boş saxlamaq olar (gecə işçisinin
          səhəri istisnadır).
        </div>
        {message && <div className="fb fb-err" style={{ marginBottom: 10 }}><span>{message}</span></div>}
        <div className="tbl-wrap tbl-cards tbl-dense">
          <table>
            <thead>
              <tr><th>İşçi</th><th>Skanın vaxtı</th><th>Niyə saxlanılıb</th><th>Aid olduğu qeyd</th><th>Qərar</th></tr>
            </thead>
            <tbody>
              {rows.map((r) => (
                <tr key={r.keptScanId}>
                  <td data-label="İşçi" style={{ fontWeight: 700, color: 'var(--c900)' }}>
                    <EmployeeLink id={r.employeeId} name={r.employeeName} />
                    <div className="muted" style={{ fontSize: 12, fontWeight: 400 }}>{r.locationName ?? '—'}</div>
                  </td>
                  <td data-label="Skanın vaxtı" className="mono" style={{ fontSize: 12 }}>
                    {fmtDateTime(r.scanAtUtc)}
                    <div style={{ display: 'flex', gap: 4, flexWrap: 'wrap', marginTop: 2 }}>
                      {r.offline && <span className="pill pill-info">oflayn · çatıb {fmtDateTime(r.receivedAtUtc)}</span>}
                      {r.offlineFlags && <span className="pill pill-warn">vaxt şübhəli</span>}
                      {r.mockLocation && <span className="pill pill-warn">saxta GPS</span>}
                      {r.accuracyMeters != null && <span className="pill">GPS ±{r.accuracyMeters} m</span>}
                    </div>
                    {r.hasPhoto && mayViewPhotos && (
                      photos[r.keptScanId] === undefined
                        ? <button className="btn btn-sm" style={{ marginTop: 4 }} onClick={() => void showPhoto(r)}>Şəkil</button>
                        : photos[r.keptScanId]
                          ? <img src={photos[r.keptScanId]!} alt={`${r.employeeName} — skanın şəkli`}
                              style={{ marginTop: 4, width: 72, height: 96, objectFit: 'cover', borderRadius: 8 }} />
                          : <div className="muted" style={{ fontSize: 11 }}>Şəkil açılmadı</div>
                    )}
                  </td>
                  <td data-label="Niyə saxlanılıb" style={{ fontSize: 12 }}>{keptWhy(r)}</td>
                  <td data-label="Aid olduğu qeyd" className="mono" style={{ fontSize: 12 }}>
                    {r.related ? <>{fmtDate(r.related.attendanceDate)}<div>{relatedText(r)}</div></> : '—'}
                  </td>
                  <td data-label="Qərar">
                    {r.decidable ? (
                      <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap', alignItems: 'center' }}>
                        {r.canCheckIn && (
                          <button className="btn btn-sm btn-primary" disabled={busy !== null} onClick={() => void decide(r, 'CheckIn')}>
                            Giriş et
                          </button>
                        )}
                        {r.canCheckOut && (
                          <button className="btn btn-sm btn-primary" disabled={busy !== null} onClick={() => void decide(r, 'CheckOut')}>
                            Çıxış et
                          </button>
                        )}
                        {r.canCheckInAndOut && (
                          <button className="btn btn-sm btn-primary" disabled={busy !== null}
                            onClick={() => void decide(r, 'CheckInAndOut')}>
                            {CHECK_IN_AND_OUT_LABEL}
                          </button>
                        )}
                        <button className="btn btn-sm" disabled={busy !== null} onClick={() => void decide(r, 'NewStretch')}>
                          Yeni blok
                        </button>
                        <input
                          className="inp"
                          type="datetime-local"
                          value={exits[r.keptScanId] ?? ''}
                          min={toCompanyInputValue(r.scanAtUtc)}
                          disabled={busy !== null}
                          aria-label={`${r.employeeName} — yeni blokun çıxış vaxtı (istəyə görə)`}
                          title="Yeni blokun çıxış vaxtı (istəyə görə)"
                          onChange={(e) => setExits((prev) => ({ ...prev, [r.keptScanId]: e.target.value }))}
                        />
                        <button className="btn btn-sm" disabled={busy !== null} onClick={() => void decide(r, 'Dismiss')}>
                          Rədd et
                        </button>
                      </div>
                    ) : (
                      <span className="muted" style={{ fontSize: 12 }}>Admin qərar verməlidir</span>
                    )}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </div>
    </>
  )
}
