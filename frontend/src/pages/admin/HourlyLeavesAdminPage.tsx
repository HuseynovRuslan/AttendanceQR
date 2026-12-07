import { useCallback, useEffect, useId, useRef, useState } from 'react'
import { useAuth } from '../../auth/AuthContext'
import { useHolds, useScopedRole } from '../../auth/AccessContext'
import { EmployeeLink } from '../../components/EmployeeLink'
import { IconCheck, IconClock, IconX } from '../../components/icons'
import { getEmployeeSelection } from '../../api/admin'
import { getLeaveSubjects } from '../../api/manager'
import {
  approveHourlyLeave, createHourlyLeave, getHourlyLeaves, rejectHourlyLeave, revokeHourlyLeave,
  type HourlyLeave, type HourlyLeaveStatus,
} from '../../api/hourlyLeave'
import {
  companyToday, dateLabel, durationLabel, errorText, formProblem, minutesBetween, STATUS_LABEL,
} from '../../lib/hourlyLeave'
import { listFailureText } from '../../lib/listFailure'

type Filter = HourlyLeaveStatus | 'all'
type Kind = 'approve' | 'reject' | 'revoke'

const FILTERS: { key: Filter; label: string }[] = [
  { key: 'Pending', label: 'Gözləyir' },
  { key: 'Approved', label: 'Təsdiqlənib' },
  { key: 'Rejected', label: 'Rədd edilib' },
  { key: 'all', label: 'Hamısı' },
]

/** The badge carries the word; the colour only repeats it. */
const BADGE: Record<HourlyLeaveStatus, string> = {
  Pending: 'b-late',
  Approved: 'b-present',
  Rejected: 'b-absent',
  Cancelled: 'b-permission',
  Revoked: 'b-permission',
}

const DONE: Record<Kind, string> = {
  approve: 'Təsdiqləndi.',
  reject: 'Rədd edildi.',
  revoke: 'İcazə ləğv edildi — həmin saatlar yenidən iş vaxtı sayılır.',
}

const OFFLINE = 'Bağlantı alınmadı. Yenidən cəhd edin.'

/**
 * «Saatlıq icazələr» — the requests that wait on a manager, and the record of what was decided.
 *
 * Who sees what is the server's answer: an administrator the whole company, a branch manager their own branches'
 * people and never themself. Deciding is «leaves.manage»; an observer reads the list only. One's own request is shown
 * and never offered for a decision — the server refuses it anyway (OwnLeave).
 *
 * The figures a decision moves — worked, leave and payable hours — are worked out by the server for the day; this
 * screen never computes them, so it cannot disagree with the report.
 */
export function HourlyLeavesAdminPage() {
  const role = useScopedRole('leaves.view')
  const isManager = role === 'Manager'
  const mayManage = useHolds('leaves.manage', true)
  const { employeeId: me } = useAuth()

  const [filter, setFilter] = useState<Filter>('Pending')
  const [from, setFrom] = useState('')
  const [to, setTo] = useState('')
  const [rows, setRows] = useState<HourlyLeave[] | null>(null)
  const [failure, setFailure] = useState<string | null>(null)
  const [switchedOff, setSwitchedOff] = useState(false)
  const [notice, setNotice] = useState<{ kind: 'ok' | 'err'; text: string } | null>(null)
  const [deciding, setDeciding] = useState<{ id: string; kind: Kind } | null>(null)
  const [formOpen, setFormOpen] = useState(false)
  // Only the newest answer may land: switching a filter twice quickly must not end on the first one's rows.
  const seq = useRef(0)

  const load = useCallback(async () => {
    const mine = ++seq.current
    setFailure(null)
    try {
      const r = await getHourlyLeaves({ status: filter, from: from || undefined, to: to || undefined })
      if (mine !== seq.current) return
      if (r.status === 200 && Array.isArray(r.data)) {
        setRows(r.data)
        setSwitchedOff(false)
        return
      }
      if (r.data && !Array.isArray(r.data) && r.data.error === 'FeatureDisabled') {
        setSwitchedOff(true)
        return
      }
      setRows(null)
      setFailure(listFailureText(r.status))
    } catch {
      if (mine !== seq.current) return
      setRows(null)
      setFailure('Siyahı yüklənmədi — bağlantını yoxlayıb yenidən cəhd edin.')
    }
  }, [filter, from, to])

  useEffect(() => { void load() }, [load])

  if (switchedOff) {
    return (
      <div className="fb fb-info" role="status">
        <IconClock />
        <span>Saatlıq icazə şirkətiniz üçün aktiv deyil. Əvvəl yazılmış icazələr və hesabatlar dəyişmir.</span>
      </div>
    )
  }

  function decided(kind: Kind) {
    setDeciding(null)
    setNotice({ kind: 'ok', text: DONE[kind] })
    void load()
  }

  return (
    <div>
      <div className="fb" style={{ marginBottom: 16, background: 'var(--c50, #f6f8f4)', color: 'var(--c500)' }}>
        <span>
          Təsdiqlənmiş saatlıq icazə həmin saatları üzrlü edir: işçi bu vaxt iş yerində olmasa da, gün pozulmuş sayılmır.
          Hesabatda <b>faktiki işlənmiş saatlar</b> və <b>icazə saatları</b> ayrıca görünür; <b>ödənişsiz</b> icazənin
          saatları maaşdan çıxılır. İşçi icazə vaxtı faktiki işləyibsə, işlədiyi saatlar silinmir və ikiqat sayılmır.
        </span>
      </div>

      {notice && (
        <div className={`fb ${notice.kind === 'ok' ? 'fb-ok' : 'fb-err'}`} role={notice.kind === 'ok' ? 'status' : 'alert'} style={{ marginBottom: 12 }}>
          {notice.kind === 'ok' ? <IconCheck /> : <IconX />}
          <span>{notice.text}</span>
        </div>
      )}

      {mayManage && (
        formOpen ? (
          <DeskForm
            isManager={isManager}
            me={me}
            onClose={() => setFormOpen(false)}
            onCreated={() => {
              setFormOpen(false)
              setNotice({ kind: 'ok', text: 'İcazə yazıldı və təsdiqləndi. «Təsdiqlənib» siyahısında görünür.' })
              void load()
            }}
          />
        ) : (
          <div style={{ marginBottom: 14 }}>
            <button type="button" className="btn btn-primary" onClick={() => { setNotice(null); setFormOpen(true) }}>
              <IconClock /> İcazə yaz
            </button>
          </div>
        )
      )}

      <div className="chip-row" role="group" aria-label="Statusa görə">
        {FILTERS.map((f) => (
          <button
            key={f.key} type="button" aria-pressed={filter === f.key}
            className={`chip${filter === f.key ? ' active' : ''}`}
            onClick={() => { setDeciding(null); setFilter(f.key) }}
          >
            {f.label}
          </button>
        ))}
      </div>

      <div style={{ display: 'flex', flexWrap: 'wrap', gap: 12, marginBottom: 14 }}>
        <label style={{ minWidth: 160 }}>
          <span className="form-label">Tarixdən</span>
          <input className="inp" type="date" value={from} max={to || undefined} onChange={(e) => setFrom(e.target.value)} />
        </label>
        <label style={{ minWidth: 160 }}>
          <span className="form-label">Tarixədək</span>
          <input className="inp" type="date" value={to} min={from || undefined} onChange={(e) => setTo(e.target.value)} />
        </label>
        {(from || to) && (
          <button type="button" className="btn btn-ghost btn-sm" style={{ alignSelf: 'flex-end' }} onClick={() => { setFrom(''); setTo('') }}>
            Tarixi təmizlə
          </button>
        )}
      </div>

      {failure && (
        <div className="fb fb-err" role="alert" style={{ marginBottom: 12 }}>
          <IconX />
          <span>
            {failure}{' '}
            <button type="button" className="btn btn-ghost btn-sm" onClick={() => void load()}>Yenidən cəhd et</button>
          </span>
        </div>
      )}

      <div className="tbl-wrap tbl-cards">
        <table>
          <thead>
            <tr>
              <th>İşçi</th>
              <th>Vaxt</th>
              <th>Səbəb</th>
              <th>Status</th>
              <th style={{ textAlign: 'right' }}>Əməliyyat</th>
            </tr>
          </thead>
          <tbody>
            {rows === null && !failure && (
              <tr>
                <td colSpan={5} className="muted" style={{ textAlign: 'center', padding: 28 }} aria-busy="true">Yüklənir…</td>
              </tr>
            )}
            {rows?.map((l) => (
              <Row
                key={l.id} leave={l} mayManage={mayManage}
                deciding={deciding?.id === l.id ? deciding.kind : null}
                onDecide={(kind) => { setNotice(null); setDeciding({ id: l.id, kind }) }}
                onClose={() => setDeciding(null)}
                onDecided={decided}
                onStale={(text) => { setDeciding(null); setNotice({ kind: 'err', text }); void load() }}
              />
            ))}
            {rows !== null && rows.length === 0 && (
              <tr>
                <td colSpan={5} className="muted" style={{ textAlign: 'center', padding: 28 }}>
                  {filter === 'Pending' ? 'Gözləyən müraciət yoxdur.' : 'Bu seçimə uyğun icazə yoxdur.'}
                </td>
              </tr>
            )}
          </tbody>
        </table>
      </div>
      {rows !== null && rows.length >= 500 && (
        <p className="muted" style={{ fontSize: 12, marginTop: 8 }}>İlk 500 qeyd göstərilir — tarix aralığını daraldın.</p>
      )}
    </div>
  )
}

function Row({ leave: l, mayManage, deciding, onDecide, onClose, onDecided, onStale }: {
  leave: HourlyLeave
  mayManage: boolean
  deciding: Kind | null
  onDecide: (kind: Kind) => void
  onClose: () => void
  onDecided: (kind: Kind) => void
  onStale: (text: string) => void
}) {
  return (
    <>
      <tr>
        {/* Each cell's content is one block — on a phone a labelled cell is a flex row (theme.css, .tbl-cards), and
            loose children turned into narrow side-by-side columns there. */}
        <td data-label="İşçi" style={{ fontWeight: 700, color: 'var(--c900)' }}>
          <div>
            <EmployeeLink id={l.employeeId} name={l.employeeName} />
            {l.locationName && <div className="muted" style={{ fontSize: 12, fontWeight: 500 }}>{l.locationName}</div>}
          </div>
        </td>
        <td data-label="Vaxt">
          <div>
            <span className="mono">{dateLabel(l.date)} · <span style={{ whiteSpace: 'nowrap' }}>{l.from}–{l.to}</span></span>
            <div className="muted" style={{ fontSize: 12 }}>{durationLabel(l.minutes)}</div>
          </div>
        </td>
        <td data-label="Səbəb">
          <div style={{ maxWidth: 320, minWidth: 0, overflowWrap: 'anywhere' }}>
            {l.reason}
            {l.requestedByName && <div className="muted" style={{ fontSize: 12 }}>Yazan: {l.requestedByName}</div>}
          </div>
        </td>
        <td data-label="Status">
          <div style={{ minWidth: 0, overflowWrap: 'anywhere' }}>
            <span className={`badge ${BADGE[l.status]}`}>{STATUS_LABEL[l.status]}</span>
            {l.status === 'Approved' && (
              <div style={{ fontSize: 12, marginTop: 4, color: l.isPaid ? 'var(--c600)' : 'var(--clay)' }}>
                {l.isPaid ? 'Ödənişli' : 'Ödənişsiz — maaşdan çıxılır'}
              </div>
            )}
            {l.decidedByName && <div className="muted" style={{ fontSize: 12, marginTop: 2 }}>Qərar: {l.decidedByName}</div>}
            {l.decisionNote && <div style={{ fontSize: 12, marginTop: 2 }}>«{l.decisionNote}»</div>}
          </div>
        </td>
        <td data-label="" style={{ textAlign: 'right' }}>
          {l.own ? (
            <span className="muted" style={{ fontSize: 12 }}>Sizin müraciətiniz — başqası qərar verir</span>
          ) : mayManage && deciding === null && (
            <div style={{ display: 'inline-flex', flexWrap: 'wrap', gap: 8, justifyContent: 'flex-end' }}>
              {l.status === 'Pending' && (
                <>
                  <button type="button" className="btn btn-primary btn-sm" onClick={() => onDecide('approve')}>
                    <IconCheck /> Təsdiqlə
                  </button>
                  <button type="button" className="btn btn-ghost-danger btn-sm" onClick={() => onDecide('reject')}>
                    <IconX /> Rədd et
                  </button>
                </>
              )}
              {l.status === 'Approved' && (
                <button type="button" className="btn btn-ghost-danger btn-sm" onClick={() => onDecide('revoke')}>
                  Ləğv et
                </button>
              )}
            </div>
          )}
        </td>
      </tr>
      {deciding && (
        <tr>
          <td colSpan={5} style={{ background: 'var(--c50)' }}>
            <DecisionPanel leave={l} kind={deciding} onClose={onClose} onDecided={onDecided} onStale={onStale} />
          </td>
        </tr>
      )}
    </>
  )
}

function DecisionPanel({ leave, kind, onClose, onDecided, onStale }: {
  leave: HourlyLeave
  kind: Kind
  onClose: () => void
  onDecided: (kind: Kind) => void
  onStale: (text: string) => void
}) {
  const [paid, setPaid] = useState(leave.isPaid)
  const [note, setNote] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const noteId = useId()
  const errId = useId()
  const noteRequired = kind !== 'approve'

  async function submit(e: React.FormEvent) {
    e.preventDefault()
    const clean = note.trim()
    if (noteRequired && clean.length < 3) {
      setError(kind === 'reject' ? 'Rədd etmə səbəbini yazın — işçi onu görəcək.' : 'Ləğv etmə səbəbini yazın — işçi onu görəcək.')
      return
    }
    setBusy(true)
    setError(null)
    try {
      const r = kind === 'approve'
        ? await approveHourlyLeave(leave.id, paid, clean || undefined)
        : kind === 'reject'
          ? await rejectHourlyLeave(leave.id, clean)
          : await revokeHourlyLeave(leave.id, clean)
      if (r.status === 200 && r.data && !('error' in r.data)) {
        onDecided(kind)
        return
      }
      const code = r.data && 'error' in r.data ? r.data.error : undefined
      // Somebody else decided it meanwhile, or it was withdrawn: the row on screen is old — say so and reload.
      if (r.status === 409 || code === 'AlreadyDecided' || code === 'LeaveNotFound') {
        onStale(errorText(code, 'Bu müraciət artıq dəyişib. Siyahı yeniləndi.'))
        return
      }
      setError(errorText(code))
    } catch {
      setError(OFFLINE)
    } finally {
      setBusy(false)
    }
  }

  const title = kind === 'approve' ? 'Təsdiq' : kind === 'reject' ? 'Rədd etmə' : 'Təsdiqlənmiş icazəni ləğv etmə'

  return (
    <form onSubmit={submit} style={{ display: 'grid', gap: 10, maxWidth: 560, padding: '4px 0' }} noValidate>
      <div style={{ fontWeight: 700, color: 'var(--c900)' }}>
        {title}: {leave.employeeName}, {dateLabel(leave.date)} {leave.from}–{leave.to}
      </div>
      {kind === 'approve' && (
        <div>
          <span className="form-label" id={`${noteId}-pay`}>Ödəniş</span>
          <div className="seg" role="group" aria-labelledby={`${noteId}-pay`} style={{ maxWidth: 360 }}>
            <button type="button" className="seg-btn" aria-pressed={paid} onClick={() => setPaid(true)}>Ödənişli</button>
            <button type="button" className="seg-btn" aria-pressed={!paid} onClick={() => setPaid(false)}>Ödənişsiz</button>
          </div>
          <p className="muted" style={{ fontSize: 12, margin: '6px 0 0' }}>
            {paid
              ? 'İcazə saatları ödənişə hesablanır.'
              : `${durationLabel(leave.minutes)} maaşdan çıxılacaq — günün öz iş saatına nisbətdə.`}
          </p>
        </div>
      )}
      {kind === 'revoke' && (
        <p style={{ fontSize: 13, margin: 0, color: 'var(--c600)' }}>
          Ləğv edildikdən sonra bu saatlar yenidən iş vaxtı sayılır və günün hesabı yenidən aparılır.
        </p>
      )}
      <div>
        <label className="form-label" htmlFor={noteId}>{noteRequired ? 'Səbəb (işçi görəcək)' : 'Qeyd (istəyə bağlı)'}</label>
        <textarea
          id={noteId} className="inp" rows={2} maxLength={500} value={note}
          aria-invalid={error && noteRequired ? true : undefined}
          aria-describedby={error ? errId : undefined}
          onChange={(e) => setNote(e.target.value)}
        />
        {error && <div className="field-err" id={errId} role="alert"><IconX /> {error}</div>}
      </div>
      <div style={{ display: 'flex', flexWrap: 'wrap', gap: 8 }}>
        <button type="submit" className={`btn btn-sm ${kind === 'approve' ? 'btn-primary' : 'btn-danger'}`} disabled={busy}>
          {busy ? 'Göndərilir…' : kind === 'approve' ? 'Təsdiqlə' : kind === 'reject' ? 'Rədd et' : 'Ləğv et'}
        </button>
        <button type="button" className="btn btn-ghost btn-sm" onClick={onClose} disabled={busy}>Bağla</button>
      </div>
    </form>
  )
}

interface Person { id: string; name: string; hint: string | null }

/**
 * A manager or administrator entering an hourly leave themself — somebody without a phone, or a request made in
 * person. Granted at once. Who may be picked is the server's own list for the caller (the admin's staff selection, a
 * manager's leave subjects), loaded only when the form is opened; the server checks the person again on save.
 */
function DeskForm({ isManager, me, onClose, onCreated }: {
  isManager: boolean
  me: string | null
  onClose: () => void
  onCreated: () => void
}) {
  const [people, setPeople] = useState<Person[] | null>(null)
  const [peopleFailed, setPeopleFailed] = useState(false)
  const [employeeId, setEmployeeId] = useState('')
  const [date, setDate] = useState(companyToday())
  const [from, setFrom] = useState('')
  const [to, setTo] = useState('')
  const [reason, setReason] = useState('')
  const [paid, setPaid] = useState(true)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const id = useId()

  useEffect(() => {
    let live = true
    void (async () => {
      try {
        let list: Person[]
        if (isManager) {
          const r = await getLeaveSubjects()
          if (r.status !== 200 || !Array.isArray(r.data)) throw new Error('subjects')
          list = r.data.filter((p) => !p.isSelf).map((p) => ({ id: p.id, name: p.fullName, hint: p.position }))
        } else {
          const r = await getEmployeeSelection()
          if (r.status !== 200 || !Array.isArray(r.data)) throw new Error('selection')
          list = r.data.filter((p) => p.isActive && p.id !== me).map((p) => ({ id: p.id, name: p.fullName, hint: p.locationName }))
        }
        list.sort((a, b) => a.name.localeCompare(b.name, 'az'))
        if (live) setPeople(list)
      } catch {
        if (live) setPeopleFailed(true)
      }
    })()
    return () => { live = false }
  }, [isManager, me])

  const minutes = minutesBetween(from, to)

  async function submit(e: React.FormEvent) {
    e.preventDefault()
    if (!employeeId) {
      setError('İşçini seçin.')
      return
    }
    const issue = formProblem(from, to, reason)
    if (issue) {
      setError(issue)
      return
    }
    setBusy(true)
    setError(null)
    try {
      const r = await createHourlyLeave({ employeeId, date, from, to, reason: reason.trim(), isPaid: paid })
      if ((r.status === 201 || r.status === 200) && r.data && !('error' in r.data)) {
        onCreated()
        return
      }
      setError(errorText(r.data && 'error' in r.data ? r.data.error : undefined))
    } catch {
      setError(OFFLINE)
    } finally {
      setBusy(false)
    }
  }

  return (
    <form onSubmit={submit} className="card card-pad" style={{ marginBottom: 16, display: 'grid', gap: 12, maxWidth: 640 }} noValidate>
      <div className="card-title" style={{ marginBottom: 0 }}>Saatlıq icazə yaz</div>
      <p className="muted" style={{ fontSize: 12.5, margin: 0 }}>
        Telefonu olmayan və ya müraciəti şifahi edən işçi üçün. Yazılan icazə dərhal təsdiqlənmiş sayılır.
      </p>
      <div>
        <label className="form-label" htmlFor={`${id}-who`}>İşçi</label>
        {peopleFailed ? (
          <div className="field-err" role="alert"><IconX /> İşçi siyahısı yüklənmədi — formu bağlayıb yenidən açın.</div>
        ) : (
          <select
            id={`${id}-who`} className="inp" value={employeeId} disabled={people === null}
            onChange={(e) => setEmployeeId(e.target.value)}
          >
            <option value="">{people === null ? 'Yüklənir…' : 'İşçini seçin'}</option>
            {people?.map((p) => (
              <option key={p.id} value={p.id}>{p.hint ? `${p.name} — ${p.hint}` : p.name}</option>
            ))}
          </select>
        )}
      </div>
      <div className="form-row cols2" style={{ marginBottom: 0 }}>
        <div>
          <label className="form-label" htmlFor={`${id}-date`}>Tarix</label>
          <input
            id={`${id}-date`} className="inp" type="date" value={date}
            min={companyToday(-62)} max={companyToday(365)} onChange={(e) => setDate(e.target.value)}
          />
        </div>
        <div>
          <span className="form-label" id={`${id}-pay`}>Ödəniş</span>
          <div className="seg" role="group" aria-labelledby={`${id}-pay`}>
            <button type="button" className="seg-btn" aria-pressed={paid} onClick={() => setPaid(true)}>Ödənişli</button>
            <button type="button" className="seg-btn" aria-pressed={!paid} onClick={() => setPaid(false)}>Ödənişsiz</button>
          </div>
        </div>
      </div>
      <div className="form-row cols2" style={{ marginBottom: 0 }}>
        <div>
          <label className="form-label" htmlFor={`${id}-from`}>Başlanğıc</label>
          <input id={`${id}-from`} className="inp" type="time" step={300} value={from} onChange={(e) => setFrom(e.target.value)} />
        </div>
        <div>
          <label className="form-label" htmlFor={`${id}-to`}>Bitmə</label>
          <input id={`${id}-to`} className="inp" type="time" step={300} value={to} onChange={(e) => setTo(e.target.value)} />
        </div>
      </div>
      <p className="muted" style={{ fontSize: 12.5, margin: 0 }} aria-live="polite">
        {minutes !== null ? <>Müddət: <b style={{ color: 'var(--c900)' }}>{durationLabel(minutes)}</b></> : 'Müddət saatları seçəndə hesablanır.'}
      </p>
      <div>
        <label className="form-label" htmlFor={`${id}-why`}>Səbəb</label>
        <textarea id={`${id}-why`} className="inp" rows={2} maxLength={500} value={reason} onChange={(e) => setReason(e.target.value)} />
      </div>
      {error && <div className="fb fb-err" role="alert"><IconX /><span>{error}</span></div>}
      <div style={{ display: 'flex', flexWrap: 'wrap', gap: 8 }}>
        <button type="submit" className="btn btn-primary" disabled={busy || people === null}>
          {busy ? 'Yazılır…' : 'İcazəni yaz'}
        </button>
        <button type="button" className="btn btn-ghost" onClick={onClose} disabled={busy}>Bağla</button>
      </div>
    </form>
  )
}
