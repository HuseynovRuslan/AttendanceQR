import { useCallback, useEffect, useRef, useState } from 'react'
import {
  EMPLOYMENT_DATES_REASON_MAX,
  getEmploymentDatesHistory,
  setEmploymentDates,
  type EmploymentDatesChange,
} from '../../api/admin'
import { IconChevronDown, IconX } from '../../components/icons'
import { fmtDate, fmtDateWords } from '../../lib/format'
import { fmtStamp } from '../../lib/serviceLength'
import { HistoryToggle } from './HistoryToggle'

const ERROR_TEXT: Record<string, string> = {
  TerminationBeforeHire: 'İşdən çıxma tarixi işə qəbul tarixindən əvvəl ola bilməz',
  DateOutOfRange: 'Tarix düzgün deyil',
  EmployeeNotFound: 'İşçi tapılmadı',
  ReasonRequired: 'Dəyişikliyin səbəbini yazın — tarixlər maaşı dəyişir və jurnala yazılır',
  ReasonTooLong: `Səbəb ${EMPLOYMENT_DATES_REASON_MAX} simvoldan uzun ola bilməz`,
}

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
 * reason and who made it, and the card lists them under «Dəyişiklik tarixçəsi» — the newest first, the rest folded.
 *
 * Reached as …#employment (the HR list's missing hire date), the card comes into view with the hire date field ready.
 */
export function EmploymentDatesCard({
  employeeId,
  hireDate,
  terminationDate,
  isActive,
  canEdit,
  onSaved,
  fullName,
  locationName,
}: {
  employeeId: string
  hireDate: string | null | undefined
  terminationDate: string | null | undefined
  isActive: boolean
  canEdit: boolean
  /** The dates as stored — the card's parent keeps its copy of the person in step without a reload. */
  onSaved: (hireDate: string | null, terminationDate: string | null) => void
  /** Whose dates they are, said again by the reason field while a change is being made. */
  fullName?: string | null
  locationName?: string | null
}) {
  const root = useRef<HTMLDivElement>(null)
  const hireInput = useRef<HTMLInputElement>(null)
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

  // Opened from the HR list's «Yoxdur» (…#employment): into view, and the keyboard on the hire date.
  useEffect(() => {
    if (window.location.hash !== '#employment') return
    root.current?.scrollIntoView?.({ block: 'start' })
    if (canEdit) hireInput.current?.focus({ preventScroll: true })
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  const dirty = (hire || null) !== (hireDate ?? null) || (leave || null) !== (terminationDate ?? null)
  // The picker's face is the browser's: under it, the date it holds in words (fmtDateWords). Display only.
  const hireWords = fmtDateWords(hire)
  const leaveWords = fmtDateWords(leave)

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

  // The newest change first and on its own; the rest behind one button.
  const sorted = history ? [...history].sort((a, b) => Date.parse(b.atUtc) - Date.parse(a.atUtc)) : null
  const shown = sorted && !showAll ? sorted.slice(0, 1) : sorted
  const histId = `employment-hist-${employeeId}`

  return (
    <div ref={root} id="employment" className="card card-pad hrp-card">
      <div className="card-title hrp-title">Əmək müddəti</div>
      <p className="hrp-lead">Maaş bu tarixlərə görə hesablanır. Hər dəyişiklik səbəbi ilə jurnala yazılır.</p>
      <details className="hl-help hrp-help hrp-help-card">
        <summary>Ətraflı <IconChevronDown aria-hidden="true" /></summary>
        <ul>
          <li>
            Ayın ortasında işə başlayan və ya işdən çıxan işçinin maaşı əmək müddətinə düşən iş günlərinə mütənasib
            hesablanır.
          </li>
          <li>Hesabın aktivləşdirilməsi və ya deaktiv edilməsi bu tarixləri dəyişmir — onları ayrıca yazın.</li>
          <li>Tarix avtomatik təxmin edilmir: nə qeydiyyat, nə aktivləşdirmə, nə ilk skan tarixi götürülür.</li>
          <li>Hər dəyişiklik səbəbi və icraçısı ilə jurnala yazılır.</li>
        </ul>
      </details>

      {/* Item 3 of the owner's review: an employment period nobody entered is said, never guessed. */}
      {!hireDate && (
        <div className="fb fb-warn" style={{ marginBottom: 12 }}>
          <span>
            <b>Əmək müddəti məlum deyil:</b> işə qəbul tarixi yazılmayıb. Maaş hesabat dövrünün əvvəlindən işləmiş kimi
            hesablanır — işə qəbul əmrindəki tarixi yazın.
          </span>
        </div>
      )}

      {!isActive && !terminationDate && (
        <div className="fb fb-warn" style={{ marginBottom: 12 }}>
          <span>
            Hesab deaktivdir, işdən çıxma tarixi isə yazılmayıb — maaş dövrün sonunadək hesablanır. İşçi işdən çıxıbsa,
            son iş gününü yazın.
          </span>
        </div>
      )}

      {canEdit ? (
        <>
          <div className="form-row cols2">
            <div>
              <label className="form-label" htmlFor={`employment-hire-${employeeId}`}>İşə qəbul tarixi</label>
              <input
                ref={hireInput}
                id={`employment-hire-${employeeId}`}
                className="inp"
                type="date"
                value={hire}
                max={leave || undefined}
                aria-describedby={hireWords ? `employment-hire-say-${employeeId}` : undefined}
                onChange={(e) => { setHire(e.target.value); setSaved(false) }}
              />
              {hireWords && <p className="hrp-date-say" id={`employment-hire-say-${employeeId}`}>{hireWords}</p>}
            </div>
            <div>
              <label className="form-label" htmlFor={`employment-leave-${employeeId}`}>İşdən çıxma tarixi (son iş günü)</label>
              <input
                id={`employment-leave-${employeeId}`}
                className="inp"
                type="date"
                value={leave}
                min={hire || undefined}
                aria-describedby={leaveWords ? `employment-leave-say-${employeeId}` : undefined}
                onChange={(e) => { setLeave(e.target.value); setSaved(false) }}
              />
              {leaveWords && <p className="hrp-date-say" id={`employment-leave-say-${employeeId}`}>{leaveWords}</p>}
            </div>
          </div>
          {dirty && (
            <div className="form-row">
              <div>
                {fullName && (
                  <p className="hrp-form-who hrp-form-who-in">
                    <b>{fullName}</b>
                    {locationName && <span>{locationName}</span>}
                  </p>
                )}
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
                <div className="hrp-count">{reason.length}/{EMPLOYMENT_DATES_REASON_MAX}</div>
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
            <div style={{ fontSize: 14, color: hireDate ? 'var(--c900)' : 'var(--c500)' }}>
              {hireDate ? fmtDate(hireDate) : '—'}
            </div>
          </div>
          <div>
            <div className="form-label">İşdən çıxma tarixi</div>
            <div style={{ fontSize: 14, color: terminationDate ? 'var(--c900)' : 'var(--c500)' }}>
              {terminationDate ? fmtDate(terminationDate) : '—'}
            </div>
          </div>
        </div>
      )}

      {sorted && shown && sorted.length > 0 && (
        <div className="hrp-hist">
          <h3 className="form-label hrp-hist-t">Dəyişiklik tarixçəsi</h3>
          <ul id={histId}>
            {shown.map((c, i) => (
              <li key={`${c.atUtc}-${i}`}>
                <div className="hrp-hist-m">
                  {fmtStamp(c.atUtc)} · {c.bySupport ? 'Dəstək xidməti' : c.byName ?? '—'}
                </div>
                {c.hireFrom !== c.hireTo && (
                  <div>İşə qəbul: {dateOrDash(c.hireFrom)} → <b>{dateOrDash(c.hireTo)}</b></div>
                )}
                {c.terminationFrom !== c.terminationTo && (
                  <div>İşdən çıxma: {dateOrDash(c.terminationFrom)} → <b>{dateOrDash(c.terminationTo)}</b></div>
                )}
                <div className="hrp-hist-r">Səbəb: {c.reason}</div>
              </li>
            ))}
          </ul>
          {sorted.length > 1 && (
            <HistoryToggle open={showAll} older={sorted.length - 1} controls={histId} onToggle={() => setShowAll((v) => !v)} />
          )}
        </div>
      )}
    </div>
  )
}

function dateOrDash(d: string | null): string {
  return d ? fmtDate(d) : '—'
}
