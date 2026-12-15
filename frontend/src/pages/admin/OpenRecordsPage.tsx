import { useEffect, useState } from 'react'
import { EmployeeLink } from '../../components/EmployeeLink'
import { AWAITING_APPROVAL, CORRECTION_ERROR, MAX_SPAN_HOURS, correctionError, useCorrectionReason } from '../../components/CorrectionReason'
import { adminUpdateRecord, closeOpenDays, getOpenRecords, type OpenRecord } from '../../api/attendance'
import { IconCheck, IconClock, IconX } from '../../components/icons'
import { fmtDate, fmtDateTime, fmtTime, fromCompanyInputValue, toCompanyInputValue } from '../../lib/format'
import { useHolds } from '../../auth/AccessContext'

// datetime-local <-> ISO, matching EmployeesPage. The input reads/writes the admin's local time; the
// wire is always UTC ISO.
function toLocalInput(d: Date): string {
  // The company's wall clock, not the device's — see toCompanyInputValue. This screen WRITES the hour
  // an employee is paid for, so a reader's timezone must never reach it.
  return toCompanyInputValue(d.toISOString())
}

// Default check-out: the check-in's own date at 18:00 local — a plausible end of a work day, which
// the admin can override. There is no per-employee schedule to derive a truer value from yet.
// Never for «Elastik qrafik» (r.flexible): it has no end of day, and a blind «Bağla» on 18:00 paid hours that
// nobody worked — or took away hours somebody did. The box starts empty there and «Bağla» waits for a real time.
function defaultCheckout(checkInIso: string): string {
  const d = new Date(checkInIso)
  d.setHours(18, 0, 0, 0)
  return toLocalInput(d)
}

/** Why a close was refused, said plainly — «Bağlanmadı» alone sent a manager to the owner to ask. */
/** DAT-001: a batch that ended on a busy person may have closed the days before it — the list is read again. */
const BATCH_BUSY =
  'Bir işçinin qeydləri bu an başqa əməliyyatla yazılırdı, ona görə bağlama yarımçıq qaldı. Siyahı yeniləndi — hələ açıq qalan günləri bir neçə saniyədən sonra yenidən bağlayın.'

const CLOSE_ERROR: Record<string, string> = {
  OutOfScope: 'Bu günü siz bağlaya bilməzsiniz — admin bağlamalıdır',
  CheckOutInFuture: 'Çıxış vaxtı gələcəkdə ola bilməz',
  CheckOutBeforeCheckIn: 'Çıxış girişdən əvvəl ola bilməz',
  RecordNotFound: 'Bu gün artıq bağlanıb — səhifəni yeniləyin',
  // Since 2026-10-15: every correction says why, and nobody closes their own day.
  ...CORRECTION_ERROR,
}

export function OpenRecordsPage() {
  // The list is «attendance.view»; closing a day is a correction — «attendance.correct».
  const mayCorrect = useHolds('attendance.correct', true)
  const { ask: askReason, dialog: reasonDialog } = useCorrectionReason()
  const [rows, setRows] = useState<OpenRecord[] | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busyId, setBusyId] = useState<string | null>(null)
  // Per-row chosen check-out, keyed by recordId; seeded lazily from defaultCheckout.
  const [times, setTimes] = useState<Record<string, string>>({})
  // Which rows the batch will close. Empty by default and never "all open days" implicitly: this
  // writes hours people are paid for, so the admin ticks what they are willing to vouch for.
  const [picked, setPicked] = useState<Set<string>>(new Set())
  const [bulkBusy, setBulkBusy] = useState(false)
  const [done, setDone] = useState<string | null>(null)

  useEffect(() => {
    void load()
  }, [])

  async function load() {
    const { status, data } = await getOpenRecords()
    if (status === 200 && Array.isArray(data)) {
      setRows(data)
      setError(null)
    } else if (status === 403) {
      setError('İcazəniz yoxdur')
    } else {
      setError('Yüklənmədi')
    }
  }

  function toggle(id: string) {
    setPicked((prev) => {
      const next = new Set(prev)
      if (next.has(id)) next.delete(id)
      else next.add(id)
      return next
    })
  }

  /**
   * Closes every ticked day at its own shift end — the server decides the hour, per employee, per
   * date. One at a time this screen is a chore nobody finishes: the list only grows and every row
   * costs the same three clicks.
   */
  async function closePicked() {
    const ids = [...picked]
    if (ids.length === 0) return
    // One reason for the batch, written into each day's audit line.
    const reason = await askReason({
      title: `${ids.length} gün bağlansın?`,
      detail: 'Hər gün həmin işçinin öz növbəsinin bitmə saatı ilə yazılacaq. Öz gününüz varsa, toxunulmur.',
      confirmLabel: 'Bağla',
    })
    if (!reason) return

    setBulkBusy(true)
    setError(null)
    setDone(null)
    const { status, data } = await closeOpenDays(ids, reason)
    setBulkBusy(false)

    if (status !== 200 || !data || 'error' in data) {
      const code = data && typeof data === 'object' && 'error' in data ? String((data as { error: unknown }).error) : ''
      if (code === 'PersonBusy') {
        // DAT-001: the batch commits day by day, so a «busy» answer can come after some days were closed — never
        // «nothing changed» here. The list is read again to show what is still open, and the choice starts over.
        setPicked(new Set())
        await load()
        setError(BATCH_BUSY)
        return
      }
      setError(CLOSE_ERROR[code] ?? 'Bağlanmadı')
      return
    }
    setDone(
      [
        `${data.closed} gün bağlandı`,
        data.awaiting ? `${data.awaiting} gün (öz gününüz) təsdiqə göndərildi` : null,
        data.skipped > 0 ? `${data.skipped} gün toxunulmadı (bugünkü, hələ bitməyən növbə və ya səlahiyyətdən kənar)` : null,
        data.flexible ? `${data.flexible} sərbəst qrafikli sessiya toxunulmadı — çıxış saatını sətirdə əl ilə yazın` : null,
        // DAT-001: the shift's end would have written an impossible day (over MAX_SPAN_HOURS, or over another stretch).
        data.implausible ? `${data.implausible} gün toxunulmadı — növbənin sonu ilə bağlamaq ${MAX_SPAN_HOURS} saatdan uzun və ya başqa qeydlə üst-üstə düşən gün yaradardı; real çıxış saatını sətirdə yazın` : null,
        // DAT-001: another write of that person's (a scan, another admin) held their days past the wait.
        data.busy ? `${data.busy} gün toxunulmadı — həmin işçinin qeydləri bu an başqa əməliyyatla yazılırdı; bir neçə saniyədən sonra yenidən bağlayın` : null,
      ].filter(Boolean).join(' · '),
    )
    setPicked(new Set())
    await load()
  }

  function timeFor(r: OpenRecord): string {
    return times[r.recordId] ?? (r.flexible ? '' : defaultCheckout(r.checkInAtUtc))
  }

  async function close(r: OpenRecord) {
    const local = timeFor(r)
    // An empty (or half-typed — the browser reports those as empty) box is never a time.
    if (!local) {
      setError(r.flexible ? 'Sərbəst iş qrafiki: real çıxış tarixini və saatını yazın' : 'Çıxış vaxtını daxil edin')
      return
    }
    const iso = fromCompanyInputValue(local)
    if (new Date(iso) < new Date(r.checkInAtUtc)) {
      setError('Çıxış girişdən əvvəl ola bilməz')
      return
    }
    const reason = await askReason({
      title: `${r.employeeName} · ${fmtDate(r.attendanceDate)}`,
      detail: `Çıxış vaxtı ${fmtTime(iso)} kimi yazılacaq.`,
      confirmLabel: 'Bağla',
    })
    if (!reason) return
    setBusyId(r.recordId)
    setError(null)
    const { status, data } = await adminUpdateRecord(r.recordId, undefined, iso, reason)
    if (status === 200) {
      setRows((prev) => (prev ?? []).filter((x) => x.recordId !== r.recordId))
    } else if (status === 202) {
      setDone(AWAITING_APPROVAL)
    } else {
      setError(correctionError(data, 'Bağlanmadı', CLOSE_ERROR))
    }
    setBusyId(null)
  }

  const count = rows?.length ?? 0
  const empty = rows !== null && count === 0
  // A manager's list carries days they may see but not close — their own, a fellow manager's, an
  // admin's. Those stay on the list (the day is still open, still zero hours) but nothing on the row
  // pretends it can be fixed from here, and selecting «all» selects only what can.
  const canClose = (r: OpenRecord) => r.closable !== false
  const closable = (rows ?? []).filter(canClose)
  // The batch closes each day at its shift's end — a flexible session has none, so it is closed one at a time,
  // with the time the admin types. Left out of «Hamısını seç» rather than skipped by the server after the fact.
  const batchable = closable.filter((r) => !r.flexible)
  const closableCount = batchable.length
  const flexibleCount = closable.length - closableCount

  return (
    <div>
      {reasonDialog}
      <div style={{ marginBottom: 14 }}>
        <h1 style={{ fontSize: 18, fontWeight: 800, color: 'var(--c900)' }}>Çıxışı unudulan günlər</h1>
        <div className="muted" style={{ fontSize: 13 }}>
          Giriş edib çıxış etməyən günlər. Çıxış təyin edilməsə, həmin gün hesabatda 0 saat sayılır.
        </div>
      </div>

      {error && (
        <div className="fb fb-err" style={{ marginBottom: 12 }}>
          <IconX />
          <span>{error}</span>
        </div>
      )}

      {done && (
        <div className="fb fb-ok" style={{ marginBottom: 12 }}>
          <IconCheck />
          <span>{done}</span>
        </div>
      )}

      {count > 0 && (
        <div className="card card-pad" style={{ marginBottom: 14, borderColor: '#fde68a', background: '#fffbeb' }}>
          <div style={{ display: 'flex', alignItems: 'center', gap: 12, flexWrap: 'wrap' }}>
            <div style={{ flex: 1, minWidth: 220 }}>
              <div style={{ fontWeight: 700, color: '#92400e' }}>
                ⚠️ {count} gün çıxış gözləyir
              </div>
              <div style={{ fontSize: 13, color: 'var(--c600)', marginTop: 2 }}>
                Sətirləri seçib birdəfəlik bağlaya, ya da hər birinin vaxtını əl ilə yoxlayıb «Bağla»
                düyməsinə basa bilərsiniz. Toplu bağlamada hər gün <b>həmin işçinin öz növbəsinin
                bitmə saatı</b> ilə yazılır.
              </div>
              {closable.length < count && (
                <div style={{ fontSize: 13, color: 'var(--c600)', marginTop: 6 }}>
                  {count - closable.length} gün — sizin özünüzün, həmkar menecerin və ya adminin — yalnız admin
                  tərəfindən bağlana bilər.
                </div>
              )}
              {flexibleCount > 0 && (
                <div style={{ fontSize: 13, color: 'var(--c600)', marginTop: 6 }}>
                  {flexibleCount} sərbəst qrafikli sessiya toplu bağlanmır — sərbəst iş qrafikinin bitmə saatı yoxdur. Real çıxış
                  saatını sətirdə yazıb «Bağla» basın.
                </div>
              )}
            </div>
            {mayCorrect && <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
              <button
                className="btn btn-sm"
                onClick={() => setPicked(new Set(picked.size === closableCount ? [] : batchable.map((r) => r.recordId)))}
                disabled={bulkBusy || closableCount === 0}
              >
                {picked.size === closableCount && closableCount > 0 ? 'Seçimi ləğv et' : `Hamısını seç (${closableCount})`}
              </button>
              <button
                className="btn btn-primary btn-sm"
                onClick={() => void closePicked()}
                disabled={bulkBusy || picked.size === 0}
              >
                <IconCheck /> {bulkBusy ? 'Bağlanır…' : `Seçilmişləri bağla (${picked.size})`}
              </button>
            </div>}
          </div>
        </div>
      )}

      {/* Who forgets the most — the repeat offenders are a habit problem, not a one-off. Ranked so the
          admin knows exactly who to talk to. Only shown when someone has more than a single open day. */}
      {(() => {
        const byEmployee = new Map<string, { id: string; name: string; location: string; n: number }>()
        for (const r of rows ?? []) {
          const e = byEmployee.get(r.employeeId) ?? { id: r.employeeId, name: r.employeeName, location: r.locationName, n: 0 }
          e.n++
          byEmployee.set(r.employeeId, e)
        }
        const top = Array.from(byEmployee.values()).filter((e) => e.n > 1).sort((a, b) => b.n - a.n).slice(0, 5)
        if (top.length === 0) return null
        return (
          <div className="card card-pad" style={{ marginBottom: 14 }}>
            <div className="card-title">Ən çox unudanlar</div>
            <div className="muted" style={{ fontSize: 12, marginTop: -10, marginBottom: 12 }}>
              Təkrar unudanlar — vərdiş məsələsidir, şəxsən danışmaq ən sürətli yoldur.
            </div>
            <div style={{ display: 'flex', flexDirection: 'column' }}>
              {top.map((e, i) => (
                <div
                  key={e.id}
                  style={{ display: 'flex', alignItems: 'center', gap: 12, padding: '10px 2px', borderBottom: i < top.length - 1 ? '1px solid var(--c50)' : 'none' }}
                >
                  <span
                    style={{ width: 26, height: 26, borderRadius: 8, background: 'var(--c100)', color: 'var(--c600)', fontWeight: 800, fontSize: 12, display: 'flex', alignItems: 'center', justifyContent: 'center', flexShrink: 0 }}
                  >
                    {i + 1}
                  </span>
                  <span style={{ flex: 1, fontWeight: 700, fontSize: 13.5, color: 'var(--c900)' }}>
                    <EmployeeLink id={e.id} name={e.name} />
                  </span>
                  <span className="muted" style={{ fontSize: 12 }}>{e.location}</span>
                  <span style={{ fontWeight: 800, color: 'var(--clay)', fontSize: 14 }}>{e.n} gün</span>
                </div>
              ))}
            </div>
          </div>
        )
      })()}

      <div className="tbl-wrap tbl-cards">
        <table>
          <thead>
            <tr>
              <th style={{ width: 34 }}>
                <input
                  type="checkbox"
                  aria-label="Hamısını seç"
                  checked={closableCount > 0 && picked.size === closableCount}
                  disabled={closableCount === 0}
                  onChange={() => setPicked(new Set(picked.size === closableCount ? [] : batchable.map((r) => r.recordId)))}
                />
              </th>
              <th>İşçi</th>
              <th>Tarix</th>
              <th>Giriş</th>
              <th>Çıxış vaxtı</th>
              <th />
            </tr>
          </thead>
          <tbody>
            {(rows ?? []).map((r) => (
              <tr key={r.recordId} className={picked.has(r.recordId) ? 'is-picked' : undefined}>
                <td data-label="">
                  <input
                    type="checkbox"
                    aria-label={`${r.employeeName} — seç`}
                    checked={picked.has(r.recordId)}
                    disabled={!canClose(r) || r.flexible}
                    title={r.flexible ? 'Sərbəst qrafikli sessiya toplu bağlanmır — çıxış saatını sətirdə yazın' : undefined}
                    onChange={() => toggle(r.recordId)}
                  />
                </td>
                <td>
                  <div style={{ fontWeight: 700, color: 'var(--c900)' }}>
                    <EmployeeLink id={r.employeeId} name={r.employeeName} />
                    {r.flexible && <> <span className="pill pill-info">Sərbəst</span></>}
                  </div>
                  <div className="muted" style={{ fontSize: 12 }}>{r.locationName}</div>
                </td>
                <td data-label="Tarix" className="mono">{fmtDate(r.attendanceDate)}</td>
                <td data-label="Giriş" className="mono" style={{ display: 'flex', alignItems: 'center', gap: 4 }}>
                  <IconClock /> {fmtTime(r.checkInAtUtc)}
                </td>
                <td>
                  <input
                    className="inp"
                    type="datetime-local"
                    value={timeFor(r)}
                    min={toLocalInput(new Date(r.checkInAtUtc))}
                    disabled={!canClose(r)}
                    required={r.flexible}
                    aria-label={`${r.employeeName} — çıxış vaxtı`}
                    aria-invalid={r.flexible && !timeFor(r) ? true : undefined}
                    onChange={(e) => setTimes((prev) => ({ ...prev, [r.recordId]: e.target.value }))}
                  />
                  {r.flexible && !timeFor(r) && canClose(r) && (
                    <div className="muted" style={{ fontSize: 12, marginTop: 4 }}>
                      Sərbəst iş qrafiki — real çıxış saatını yazın
                    </div>
                  )}
                  {/* The scan that could not close it by itself (over 28 hours, or long after the shift's end): what the
                      phone saw — the real end is still typed here, under the same limits. */}
                  {r.proposedCheckOutAtUtc && (
                    <div className="muted" style={{ fontSize: 12, marginTop: 4 }}>
                      Skan: {fmtDateTime(r.proposedCheckOutAtUtc)} — növbə üçün çox gec/uzun, təsdiq gözləyir
                    </div>
                  )}
                </td>
                <td data-label="">
                  {canClose(r) && mayCorrect ? (
                    <button
                      className="btn btn-primary btn-sm"
                      disabled={busyId === r.recordId || !timeFor(r)}
                      title={!timeFor(r) ? 'Əvvəlcə çıxış vaxtını yazın' : undefined}
                      onClick={() => close(r)}
                    >
                      <IconCheck /> Bağla
                    </button>
                  ) : (
                    <span
                      className="muted"
                      style={{ fontSize: 12 }}
                      title="Menecer yalnız öz ərazisindəki adi işçilərin gününü bağlaya bilər"
                    >
                      Admin bağlamalıdır
                    </span>
                  )}
                </td>
              </tr>
            ))}
            {empty && !error && (
              <tr>
                <td colSpan={6} className="muted" style={{ textAlign: 'center', padding: 28 }}>
                  Çıxışı unudulan gün yoxdur 🎉
                </td>
              </tr>
            )}
            {rows === null && !error && (
              <tr>
                <td colSpan={6} className="muted" style={{ textAlign: 'center', padding: 28 }}>
                  Yüklənir…
                </td>
              </tr>
            )}
          </tbody>
        </table>
      </div>
    </div>
  )
}
