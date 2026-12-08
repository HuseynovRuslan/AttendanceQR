import { useEffect, useState } from 'react'
import { EmployeeLink } from '../../components/EmployeeLink'
import { getOfflineSuspects, type OfflineSuspectRow } from '../../api/admin'
import { reviewOfflineRecord, voidFraudRecord } from '../../api/attendance'
import { offlineFlagLabels, phoneVsServer } from '../../lib/offlineFlags'
import { fmtDate } from '../../lib/format'
import { companyDay } from '../../lib/notificationKinds'
import { CORRECTION_ERROR } from '../../components/CorrectionReason'

/** What a refusal from the two actions means, in the admin's words. */
function refusal(code: string | undefined): string {
  switch (code) {
    case 'OwnAttendance': return 'Öz gününüzü yoxlaya bilməzsiniz — başqa admin baxmalıdır.'
    case 'OutOfScope': return 'Bu işçi sizin filiallarınızdan deyil.'
    case 'Forbidden': return 'Bu əməliyyat üçün icazəniz yoxdur.'
    case 'RecordNotFound': return 'Qeyd tapılmadı — silinmiş ola bilər.'
    case 'ReasonRequired': return 'Səbəb yazılmalıdır.'
    case 'Changed': return 'Bu qeydə yeni oflayn skan gəlib — siyahı yeniləndi, yenidən baxın.'
    default: return (code && CORRECTION_ERROR[code]) || 'Alınmadı, yenidən cəhd edin.'
  }
}

/**
 * «Ləğv et» is offered only where the server takes it (08.12.2026, the owner's item 2): a CLOSED record of a PAST day. A
 * voided open record — or today's — would take the person's next real scans with it; the server refuses both, and the
 * card says so instead of offering a button that cannot work.
 */
function voidable(row: Pick<OfflineSuspectRow, 'checkOutAtUtc' | 'date'>, now: Date = new Date()): boolean {
  return row.checkOutAtUtc != null && row.date < companyDay(now.toISOString())
}

/**
 * «Şübhəli oflayn qeydlər» — SEC-003.
 *
 * An offline scan is recorded at the phone's time, and the phone's clock is the person's to change. The server records
 * every one (an honest crew without signal must not lose its day) and marks the ones whose time it cannot believe. This
 * card lists those nobody has looked at yet, each side with the phone's time and the time the server received it, so
 * the admin can decide without opening anything else: «Yoxlanıldı» if the day stands, «Ləğv et» if it is false (the
 * day then reads Qayıb, the record and its selfie stay), or the time corrected on the person's card.
 *
 * Date-independent, like the stuck devices above it: an unchecked one stays until somebody acts. Hidden when empty.
 */
export function OfflineSuspectsCard() {
  const [rows, setRows] = useState<OfflineSuspectRow[]>([])
  const [busy, setBusy] = useState<string | null>(null)
  const [message, setMessage] = useState<string | null>(null)

  function load() {
    void getOfflineSuspects().then((r) => {
      if (r.status === 200 && Array.isArray(r.data)) setRows(r.data)
    })
  }
  useEffect(load, [])

  const drop = (id: string) => setRows((all) => all.filter((x) => x.recordId !== id))

  /** One «Yoxlanıldı», with the reasons this screen showed. Returns the refusal code, or null when it left the list. */
  async function reviewOne(row: OfflineSuspectRow): Promise<string | null> {
    const res = await reviewOfflineRecord(row.recordId, { checkInFlags: row.checkInFlags, checkOutFlags: row.checkOutFlags })
    const error = res.data && 'error' in res.data ? res.data.error : undefined
    // Voided meanwhile, or no longer doubtful: either way it has left the list.
    if (res.status === 200 || error === 'AlreadyVoided' || error === 'NotSuspicious') {
      drop(row.recordId)
      return null
    }
    return error ?? (res.status === 403 ? 'Forbidden' : 'Failed')
  }

  async function review(row: OfflineSuspectRow) {
    setBusy(row.recordId)
    setMessage(null)
    const refused = await reviewOne(row)
    setBusy(null)
    if (refused === 'Changed') load()
    if (refused) setMessage(refusal(refused))
  }

  /**
   * Every row of one person at once — a crew offline for a week is a week of rows, and one press each is how a list
   * stops being read. Still one request per record, each with the reasons shown, so nothing synced since is covered.
   */
  async function reviewAllOf(employeeId: string) {
    const mine = rows.filter((r) => r.employeeId === employeeId && !r.isOwn)
    if (mine.length === 0) return
    if (!window.confirm(`${mine[0]!.employeeName}: ${mine.length} qeydin hamısı yoxlanıldı sayılsın?`)) return
    setBusy(employeeId)
    setMessage(null)
    let firstRefusal: string | null = null
    for (const row of mine) {
      const refused = await reviewOne(row)
      firstRefusal ??= refused
    }
    setBusy(null)
    if (firstRefusal === 'Changed') load()
    if (firstRefusal) setMessage(refusal(firstRefusal))
  }

  async function voidIt(row: OfflineSuspectRow) {
    // No «you can restore it later»: no screen restores a void yet, and that promise made a void sound cheaper than it is.
    const reason = window.prompt(
      `${row.employeeName}, ${fmtDate(row.date)}: qeyd ləğv edilsin? Gün «Qayıb» sayılacaq. Qeyd və şəkil silinmir, sübut kimi qalır.\n\nSəbəb:`,
      'Oflayn vaxt saxtadır (telefonun saatı dəyişdirilib)',
    )?.trim()
    if (!reason) return
    setBusy(row.recordId)
    setMessage(null)
    // No push to the employee: the void's own message is about a selfie, which is not why this one is voided.
    const res = await voidFraudRecord(row.recordId, reason, { notifyEmployee: false, revokeDevice: false })
    setBusy(null)
    const error = res.data && typeof res.data === 'object' && 'error' in res.data ? String(res.data.error) : undefined
    if (res.status === 200 || error === 'AlreadyVoided') drop(row.recordId)
    else setMessage(refusal(error ?? (res.status === 403 ? 'Forbidden' : undefined)))
  }

  if (rows.length === 0) return null

  // How many rows each person has that the requester may check — the «Hamısı» button shows only past one.
  const perPerson = new Map<string, number>()
  for (const r of rows) if (!r.isOwn) perPerson.set(r.employeeId, (perPerson.get(r.employeeId) ?? 0) + 1)

  return (
    <div className="card" style={{ marginBottom: 16, padding: 16, borderLeft: '3px solid var(--amber)' }}>
      <div style={{ fontWeight: 800, color: 'var(--c900)', marginBottom: 4 }}>
        ⏱️ Şübhəli oflayn qeydlər — {rows.length}
      </div>
      <div className="muted" style={{ fontSize: 12.5, marginBottom: 10 }}>
        İnternetsiz edilən skan telefonun saatı ilə yazılır. Bu qeydlərin vaxtına inanmaq çətindir — telefonun və serverin
        vaxtı yan-yanadır. Qeydlər silinmir və rədd edilmir: gün düzdürsə «Yoxlanıldı», saxtadırsa «Ləğv et» seçin,
        vaxt səhvdirsə işçinin kartında düzəldin.
      </div>
      {message && <div className="fb fb-err" style={{ marginBottom: 10 }}><span>{message}</span></div>}
      <div className="tbl-wrap tbl-cards tbl-dense">
        <table>
          <thead>
            <tr><th>İşçi</th><th>Filial</th><th>Gün</th><th>Giriş</th><th>Çıxış</th><th>Niyə şübhəli</th><th></th></tr>
          </thead>
          <tbody>
            {rows.map((r) => {
              const why = [
                ...offlineFlagLabels(r.checkInFlags).map((l) => `Giriş: ${l}`),
                ...offlineFlagLabels(r.checkOutFlags).map((l) => `Çıxış: ${l}`),
              ]
              return (
                <tr key={r.recordId}>
                  <td data-label="İşçi" style={{ fontWeight: 700, color: 'var(--c900)' }}>
                    <EmployeeLink id={r.employeeId} name={r.employeeName} />
                  </td>
                  <td data-label="Filial">{r.locationName}</td>
                  <td data-label="Gün" className="mono">{fmtDate(r.date)}</td>
                  <td data-label="Giriş" className="mono" style={{ fontSize: 12 }}>
                    {phoneVsServer(r.checkInAtUtc, r.checkInReceivedAtUtc)}
                  </td>
                  <td data-label="Çıxış" className="mono" style={{ fontSize: 12 }}>
                    {phoneVsServer(r.checkOutAtUtc, r.checkOutReceivedAtUtc)}
                  </td>
                  <td data-label="Niyə şübhəli" style={{ fontSize: 12 }}>
                    {why.join(' · ')}
                    {r.manualBy && <div className="muted">Vaxt əl ilə dəyişdirilib — {r.manualBy}</div>}
                  </td>
                  <td data-label="">
                    {r.isOwn ? (
                      <span className="muted" style={{ fontSize: 12 }}>Öz gününüz — başqa admin baxmalıdır</span>
                    ) : (
                      <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
                        <button className="btn btn-sm" disabled={busy !== null} onClick={() => void review(r)}>
                          Yoxlanıldı
                        </button>
                        {voidable(r) ? (
                          <button className="btn btn-sm btn-danger" disabled={busy !== null} onClick={() => void voidIt(r)}>
                            Ləğv et
                          </button>
                        ) : (
                          // The server refuses it too (VoidOpenRecord / VoidTodayRecord): said here before anybody tries.
                          <span className="muted" style={{ fontSize: 12 }}>
                            {r.checkOutAtUtc ? 'Ləğv: gün bitəndən sonra' : 'Ləğv: çıxış yazılandan və gün bitəndən sonra'}
                          </span>
                        )}
                        {(perPerson.get(r.employeeId) ?? 0) > 1 && (
                          <button className="btn btn-sm" disabled={busy !== null} onClick={() => void reviewAllOf(r.employeeId)}>
                            Hamısı yoxlanıldı ({perPerson.get(r.employeeId)})
                          </button>
                        )}
                      </div>
                    )}
                  </td>
                </tr>
              )
            })}
          </tbody>
        </table>
      </div>
    </div>
  )
}
