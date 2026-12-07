import { useEffect, useState } from 'react'
import { setEmploymentDates } from '../../api/admin'
import { IconX } from '../../components/icons'
import { fmtDate } from '../../lib/format'

const ERROR_TEXT: Record<string, string> = {
  TerminationBeforeHire: 'İşdən çıxma tarixi işə qəbul tarixindən əvvəl ola bilməz',
  DateOutOfRange: 'Tarix düzgün deyil',
  EmployeeNotFound: 'İşçi tapılmadı',
}

/**
 * «Əmək müddəti» — the hire and leaving dates the payroll prorates by (audit DAT-003: somebody who joined on the 20th
 * was paid the whole month).
 *
 * Entered by hand and saved on their own endpoint. Never filled in from the account: switching an account off is not
 * leaving the job (it is also a lock, a mistake, a long leave), and activation is not hiring (a bulk import activates a
 * whole crew on one day). What the card does instead is SAY when the two disagree — a switched-off account with no
 * leaving date is paid a full month, and the person who knows the real last day is the one reading this.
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
  const [busy, setBusy] = useState(false)
  const [err, setErr] = useState<string | null>(null)
  const [saved, setSaved] = useState(false)

  // A reload (after this save, or any other on the page) brings the stored dates back in.
  useEffect(() => {
    setHire(hireDate ?? '')
    setLeave(terminationDate ?? '')
  }, [hireDate, terminationDate])

  const dirty = (hire || null) !== (hireDate ?? null) || (leave || null) !== (terminationDate ?? null)

  async function save() {
    if (hire && leave && leave < hire) {
      setErr(ERROR_TEXT.TerminationBeforeHire!)
      return
    }
    setBusy(true)
    setErr(null)
    setSaved(false)
    const r = await setEmploymentDates(employeeId, hire || null, leave || null)
    setBusy(false)
    if (r.status === 200 && r.data && 'id' in r.data) {
      setSaved(true)
      onSaved(r.data.hireDate ?? null, r.data.terminationDate ?? null)
      return
    }
    const code = r.data && typeof r.data === 'object' && 'error' in r.data ? String(r.data.error) : ''
    setErr(ERROR_TEXT[code] ?? (r.status === 403 ? 'İcazəniz yoxdur' : 'Yadda saxlanmadı'))
  }

  return (
    <div className="card card-pad">
      <div className="card-title">Əmək müddəti</div>
      <p className="muted" style={{ fontSize: 12, marginTop: 0 }}>
        Maaş hesabatı ayın ortasında işə başlayan və ya işdən çıxan işçinin maaşını bu tarixlərə görə hesablayır —
        əmək müddətinə düşən iş günlərinə mütənasib. Hesabın aktivləşdirilməsi və ya deaktiv edilməsi bu tarixləri
        dəyişmir: onları ayrıca yazın.
      </p>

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
          {err && (
            <div className="fb fb-err" style={{ marginBottom: 10 }}>
              <IconX />
              <span>{err}</span>
            </div>
          )}
          {saved && !dirty && (
            <div className="fb fb-ok" style={{ marginBottom: 10 }}>
              <span>Yadda saxlanıldı</span>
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
    </div>
  )
}
