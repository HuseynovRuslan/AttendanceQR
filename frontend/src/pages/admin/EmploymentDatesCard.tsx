import { useCallback, useEffect, useState } from 'react'
import {
  EMPLOYMENT_DATES_REASON_MAX,
  getEmploymentDatesHistory,
  setEmploymentDates,
  type EmploymentDatesChange,
} from '../../api/admin'
import { IconX } from '../../components/icons'
import { fmtDate, fmtFullDateTime } from '../../lib/format'

const ERROR_TEXT: Record<string, string> = {
  TerminationBeforeHire: 'İşdən çıxma tarixi işə qəbul tarixindən əvvəl ola bilməz',
  DateOutOfRange: 'Tarix düzgün deyil',
  EmployeeNotFound: 'İşçi tapılmadı',
  ReasonRequired: 'Dəyişikliyin səbəbini yazın — tarixlər maaşı dəyişir və jurnala yazılır',
  ReasonTooLong: `Səbəb ${EMPLOYMENT_DATES_REASON_MAX} simvoldan uzun ola bilməz`,
}

/** How many recorded changes the card lists before «Hamısını göstər». */
const HISTORY_PREVIEW = 3

/**
 * «Əmək müddəti» — the hire and leaving dates the payroll prorates by (audit DAT-003: somebody who joined on the 20th
 * was paid the whole month).
 *
 * Entered by hand and saved on their own endpoint. Never filled in from the account: switching an account off is not
 * leaving the job (it is also a lock, a mistake, a long leave), and activation is not hiring (a bulk import activates a
 * whole crew on one day). What the card does instead is SAY when a date is missing — with no hire date the employment
 * period is unknown, and with a switched-off account and no leaving date the payroll pays to the end of the period —
 * and the person who knows the real dates is the one reading this.
 *
 * A change moves money, so it needs a reason, and it is kept: the audit log holds both dates before and after, the
 * reason and who made it, and the card lists them under «Dəyişiklik tarixçəsi».
 */
export function EmploymentDatesCard({
  employeeId,
  hireDate,
  terminationDate,
  isActive,
  canEdit,
  onSaved,
}: {
  employeeId: string
  hireDate: string | null | undefined
  terminationDate: string | null | undefined
  isActive: boolean
  canEdit: boolean
  /** The dates as stored — the card's parent keeps its copy of the person in step without a reload. */
  onSaved: (hireDate: string | null, terminationDate: string | null) => void
}) {
  const [hire, setHire] = useState(hireDate ?? '')
  const [leave, setLeave] = useState(terminationDate ?? '')
  const [reason, setReason] = useState('')
  const [busy, setBusy] = useState(false)
  const [err, setErr] = useState<string | null>(null)
  const [reasonMissing, setReasonMissing] = useState(false)
  const [saved, setSaved] = useState(false)
  // null: not loaded, or not ours to read (the history asks for «employees.view» company-wide) — the section hides.
  const [history, setHistory] = useState<EmploymentDatesChange[] | null>(null)
  const [showAll, setShowAll] = useState(false)

  // A reload (after this save, or any other on the page) brings the stored dates back in.
  useEffect(() => {
    setHire(hireDate ?? '')
    setLeave(terminationDate ?? '')
  }, [hireDate, terminationDate])

  const loadHistory = useCallback(async () => {
    const r = await getEmploymentDatesHistory(employeeId)
    setHistory(r.status === 200 && Array.isArray(r.data) ? r.data : null)
  }, [employeeId])

  useEffect(() => {
    void loadHistory()
  }, [loadHistory])

  const dirty = (hire || null) !== (hireDate ?? null) || (leave || null) !== (terminationDate ?? null)

  async function save() {
    if (hire && leave && leave < hire) {
      setErr(ERROR_TEXT.TerminationBeforeHire!)
      return
    }
    const why = reason.trim()
    if (!why) {
      setReasonMissing(true)
      setErr(ERROR_TEXT.ReasonRequired!)
      return
    }
    setBusy(true)
    setErr(null)
    setReasonMissing(false)
    setSaved(false)
    const r = await setEmploymentDates(employeeId, hire || null, leave || null, why)
    setBusy(false)
    if (r.status === 200 && r.data && 'id' in r.data) {
      setSaved(true)
      setReason('')
      onSaved(r.data.hireDate ?? null, r.data.terminationDate ?? null)
      void loadHistory()
      return
    }
    const body = r.data && typeof r.data === 'object' && 'error' in r.data ? r.data : null
    const code = body ? String(body.error) : ''
    if (code === 'ReasonRequired' || code === 'ReasonTooLong') setReasonMissing(true)
    setErr(
      code === 'ReasonTooLong' && body?.max
        ? `Səbəb ${body.max} simvoldan uzun ola bilməz`
        : ERROR_TEXT[code] ?? (r.status === 403 ? 'İcazəniz yoxdur' : 'Yadda saxlanmadı'),
    )
  }

  const shown = history && !showAll ? history.slice(0, HISTORY_PREVIEW) : history

  return (
    <div className="card card-pad">
      <div className="card-title">Əmək müddəti</div>
      <p className="muted" style={{ fontSize: 12, marginTop: 0 }}>
        Maaş hesabatı ayın ortasında işə başlayan və ya işdən çıxan işçinin maaşını bu tarixlərə görə hesablayır —
        əmək müddətinə düşən iş günlərinə mütənasib. Hesabın aktivləşdirilməsi və ya deaktiv edilməsi bu tarixləri
        dəyişmir: onları ayrıca yazın. Hər dəyişiklik səbəbi və icraçısı ilə jurnala yazılır.
      </p>

      {/* Item 3 of the owner's review: an employment period nobody entered is said, never guessed. */}
      {!hireDate && (
        <div className="fb fb-warn" style={{ marginBottom: 12 }}>
          <span>
            <b>Əmək müddəti məlum deyil:</b> işə qəbul tarixi yazılmayıb. Maaş hesabatı bu işçinin maaşını hesabat
            dövrünün əvvəlindən işləmiş kimi hesablayır və bunu hər sətirdə qeyd edir. Tarix avtomatik təxmin edilmir
            (nə qeydiyyat, nə aktivləşdirmə, nə ilk skan tarixi götürülür) — işə qəbul əmrindəki tarixi yazın.
          </span>
        </div>
      )}

      {!isActive && !terminationDate && (
        <div className="fb fb-warn" style={{ marginBottom: 12 }}>
          <span>
            Hesab deaktivdir, amma işdən çıxma tarixi yazılmayıb — maaş hesabatı bu işçiyə maaşı hesabat dövrünün
            sonuna qədər hesablayır. İşçi işdən çıxıbsa, son iş gününü yazın.
          </span>
        </div>
      )}

      {canEdit ? (
        <>
          <div className="form-row cols2">
            <div>
              <label className="form-label">İşə qəbul tarixi</label>
              <input
                className="inp"
                type="date"
                value={hire}
                max={leave || undefined}
                onChange={(e) => { setHire(e.target.value); setSaved(false) }}
              />
            </div>
            <div>
              <label className="form-label">İşdən çıxma tarixi (son iş günü)</label>
              <input
                className="inp"
                type="date"
                value={leave}
                min={hire || undefined}
                onChange={(e) => { setLeave(e.target.value); setSaved(false) }}
              />
            </div>
          </div>
          {dirty && (
            <div className="form-row">
              <div>
                <label className="form-label" htmlFor={`employment-reason-${employeeId}`}>
                  Dəyişikliyin səbəbi (məcburi)
                </label>
                <textarea
                  id={`employment-reason-${employeeId}`}
                  className="inp"
                  rows={2}
                  maxLength={EMPLOYMENT_DATES_REASON_MAX}
                  value={reason}
                  aria-invalid={reasonMissing && !reason.trim() ? true : undefined}
                  placeholder="məs. işə qəbul əmri №…, ərizə, səhv tarixin düzəlişi"
                  onChange={(e) => { setReason(e.target.value); setReasonMissing(false) }}
                />
                <div className="muted" style={{ fontSize: 11, textAlign: 'right' }}>
                  {reason.length}/{EMPLOYMENT_DATES_REASON_MAX}
                </div>
              </div>
            </div>
          )}
          {err && (
            <div className="fb fb-err" style={{ marginBottom: 10 }}>
              <IconX />
              <span>{err}</span>
            </div>
          )}
          {saved && !dirty && (
            <div className="fb fb-ok" style={{ marginBottom: 10 }}>
              <span>Yadda saxlanıldı və jurnala yazıldı</span>
            </div>
          )}
          <button className="btn btn-primary btn-sm" onClick={save} disabled={busy || !dirty}>
            {busy ? 'Saxlanılır…' : 'Yadda saxla'}
          </button>
        </>
      ) : (
        <div className="form-row cols2" style={{ marginBottom: 0 }}>
          <div>
            <div className="form-label">İşə qəbul tarixi</div>
            <div style={{ fontSize: 14, color: hireDate ? 'var(--c900)' : 'var(--c400)' }}>
              {hireDate ? fmtDate(hireDate) : '—'}
            </div>
          </div>
          <div>
            <div className="form-label">İşdən çıxma tarixi</div>
            <div style={{ fontSize: 14, color: terminationDate ? 'var(--c900)' : 'var(--c400)' }}>
              {terminationDate ? fmtDate(terminationDate) : '—'}
            </div>
          </div>
        </div>
      )}

      {shown && shown.length > 0 && (
        <div style={{ marginTop: 16, borderTop: '1px solid var(--c100)', paddingTop: 12 }}>
          <div className="form-label" style={{ marginBottom: 8 }}>Dəyişiklik tarixçəsi</div>
          <ul style={{ listStyle: 'none', margin: 0, padding: 0, display: 'grid', gap: 10 }}>
            {shown.map((c, i) => (
              <li key={`${c.atUtc}-${i}`} style={{ fontSize: 13 }}>
                <div className="muted" style={{ fontSize: 12 }}>
                  {fmtFullDateTime(c.atUtc)} · {c.bySupport ? 'Dəstək xidməti' : c.byName ?? '—'}
                </div>
                {c.hireFrom !== c.hireTo && (
                  <div>İşə qəbul: {dateOrDash(c.hireFrom)} → <b>{dateOrDash(c.hireTo)}</b></div>
                )}
                {c.terminationFrom !== c.terminationTo && (
                  <div>İşdən çıxma: {dateOrDash(c.terminationFrom)} → <b>{dateOrDash(c.terminationTo)}</b></div>
                )}
                <div className="muted" style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>
                  Səbəb: {c.reason}
                </div>
              </li>
            ))}
          </ul>
          {history && history.length > HISTORY_PREVIEW && (
            <button className="btn btn-ghost btn-sm" style={{ marginTop: 8 }} onClick={() => setShowAll((v) => !v)}>
              {showAll ? 'Qısalt' : `Hamısını göstər (${history.length})`}
            </button>
          )}
        </div>
      )}
    </div>
  )
}

function dateOrDash(d: string | null): string {
  return d ? fmtDate(d) : '—'
}
