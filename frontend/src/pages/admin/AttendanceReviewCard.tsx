import { useEffect, useState } from 'react'
import { EmployeeLink } from '../../components/EmployeeLink'
import { correctionError, useCorrectionReason } from '../../components/CorrectionReason'
import { getReviewRecords, resolveReview, type ReviewRecord } from '../../api/attendance'
import { fmtDate, fmtDateTime, fromCompanyInputValue, toCompanyInputValue } from '../../lib/format'

/** Why the scan set it aside, in the admin's words. */
function why(r: ReviewRecord): string {
  return r.reason === 'MorningParked'
    ? 'Axşam gəlişi bu açıq səhər qeydinin üstünə düşdü. Səhər silinmədi — kənara qoyuldu və hələ ödənilmir.'
    : 'Çıxış skanı növbəni 28 saatdan uzun edərdi və ya növbənin bitməsindən çox sonra gəldi. Qeyd açıq qalıb.'
}

/**
 * «Yoxlama gözləyən qeydlər» — what a scan could not decide by itself (08.12.2026, the owner's items 1 and 3). Nothing
 * here was deleted or refused: a morning the evening arrival used to delete is kept aside, and a check-out that would have
 * made a stretch over 28 hours (or came long after the shift's end) waits beside its open stretch. A person types the real
 * end — held by the server to the same limits as any hand-typed time — or decides it was nothing. Hidden when empty.
 */
export function AttendanceReviewCard() {
  const [rows, setRows] = useState<ReviewRecord[]>([])
  const [times, setTimes] = useState<Record<string, string>>({})
  const [busy, setBusy] = useState<string | null>(null)
  const [message, setMessage] = useState<string | null>(null)
  const correction = useCorrectionReason()

  async function load() {
    const { status, data } = await getReviewRecords()
    if (status === 200 && Array.isArray(data)) setRows(data)
  }

  useEffect(() => {
    void load()
  }, [])

  async function decide(r: ReviewRecord, outcome: 'CheckOut' | 'Dismiss') {
    let at: string | undefined
    if (outcome === 'CheckOut') {
      const typed = times[r.recordId]
      if (!typed) {
        setMessage('Real çıxış vaxtını yazın.')
        return
      }
      at = fromCompanyInputValue(typed)
    }
    const reason = await correction.ask({
      title: outcome === 'CheckOut' ? 'Real çıxış vaxtını yaz' : 'Heç nə etmə',
      detail: outcome === 'CheckOut'
        ? `${r.employeeName}, ${fmtDate(r.attendanceDate)}: çıxış ${fmtDateTime(at!)} kimi yazılsın?`
        : r.reason === 'MorningParked'
          ? 'Səhər qeydi gecənin çıxışının təkrarı idi — ödənilmədən qalacaq.'
          : 'Bu skan növbənin sonu deyildi — qeyd açıq qalır, «Çıxışı unudulan günlər»də bağlanacaq.',
      confirmLabel: 'Təsdiq et',
      cancelLabel: 'Geri qayıt',
    })
    if (reason === null) return
    setBusy(r.recordId)
    setMessage(null)
    const res = await resolveReview(r.recordId, outcome, reason, at)
    setBusy(null)
    if (res.status === 200) {
      setRows((prev) => prev.filter((x) => x.recordId !== r.recordId))
      return
    }
    setMessage(correctionError(res.data, 'Alınmadı, yenidən cəhd edin.'))
    if ((res.data as { error?: string } | null)?.error === 'NotWaitingForReview') void load()
  }

  if (rows.length === 0) return null

  return (
    <>
      {correction.dialog}
      <div className="card" style={{ marginBottom: 16, padding: 16, borderLeft: '3px solid var(--amber)' }}>
        <div style={{ fontWeight: 800, color: 'var(--c900)', marginBottom: 4 }}>
          🕓 Yoxlama gözləyən qeydlər — {rows.length}
        </div>
        <div className="muted" style={{ fontSize: 12.5, marginBottom: 10 }}>
          Skan bu qeydləri özü həll etmədi: heç nə silinmədi, heç nə rədd edilmədi. Real çıxış vaxtını yazın (24 saatlıq növbə
          və 4 saat təhvil — ən çox 28 saat) və ya «Heç nə» seçin.
        </div>
        {message && <div className="fb fb-err" style={{ marginBottom: 10 }}><span>{message}</span></div>}
        <div className="tbl-wrap tbl-cards tbl-dense">
          <table>
            <thead>
              <tr><th>İşçi</th><th>Gün</th><th>Giriş</th><th>Skanın vaxtı</th><th>Niyə</th><th>Real çıxış</th><th></th></tr>
            </thead>
            <tbody>
              {rows.map((r) => (
                <tr key={r.recordId}>
                  <td data-label="İşçi" style={{ fontWeight: 700, color: 'var(--c900)' }}>
                    <EmployeeLink id={r.employeeId} name={r.employeeName} />
                    <div className="muted" style={{ fontSize: 12, fontWeight: 400 }}>{r.locationName}</div>
                  </td>
                  <td data-label="Gün" className="mono">{fmtDate(r.attendanceDate)}</td>
                  <td data-label="Giriş" className="mono" style={{ fontSize: 12 }}>
                    {r.checkInAtUtc ? fmtDateTime(r.checkInAtUtc) : '—'}
                  </td>
                  <td data-label="Skanın vaxtı" className="mono" style={{ fontSize: 12 }}>
                    {r.proposedCheckOutAtUtc ? fmtDateTime(r.proposedCheckOutAtUtc) : '—'}
                  </td>
                  <td data-label="Niyə" style={{ fontSize: 12 }}>
                    {why(r)}
                    {r.pendingClaim && <div><span className="pill pill-info">İşçinin «çıxışı unutdum» sorğusu var</span></div>}
                  </td>
                  <td data-label="Real çıxış">
                    <input
                      className="inp"
                      type="datetime-local"
                      value={times[r.recordId] ?? ''}
                      min={r.checkInAtUtc ? toCompanyInputValue(r.checkInAtUtc) : undefined}
                      disabled={!r.decidable || busy !== null}
                      aria-label={`${r.employeeName} — real çıxış vaxtı`}
                      onChange={(e) => setTimes((prev) => ({ ...prev, [r.recordId]: e.target.value }))}
                    />
                  </td>
                  <td data-label="">
                    {r.decidable ? (
                      <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
                        <button className="btn btn-sm btn-primary" disabled={busy !== null} onClick={() => void decide(r, 'CheckOut')}>
                          Çıxışı yaz
                        </button>
                        <button className="btn btn-sm" disabled={busy !== null} onClick={() => void decide(r, 'Dismiss')}>
                          Heç nə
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
