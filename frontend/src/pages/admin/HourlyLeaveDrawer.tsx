import { useEffect, useId, useMemo, useRef, useState } from 'react'
import { getEmployeeSelection } from '../../api/admin'
import { getLeaveSubjects } from '../../api/manager'
import { createHourlyLeave, type HourlyLeave } from '../../api/hourlyLeave'
import { IconX } from '../../components/icons'
import { companyToday, durationLabel, errorText, formProblem, minutesBetween } from '../../lib/hourlyLeave'
import { matchesSearch } from '../../lib/searchFold'

export interface Person {
  id: string
  name: string
  /** Branch, or for a manager's list without one, the position — whatever tells two namesakes apart. */
  hint: string | null
}

/** How many matches the picker draws at once. A thousand-strong list is searched, not scrolled. */
const SHOWN = 50
const OFFLINE = 'Bağlantı alınmadı. Yenidən cəhd edin.'

type Field = 'who' | 'time' | 'pay' | 'reason'

/**
 * «Saatlıq icazə yaz» — a manager or administrator entering an hourly leave themself (somebody without a phone, or a
 * request made in person). Granted at once, so it opens from the right over the list instead of pushing the list down.
 *
 * Who may be picked is the server's own list for the caller — the admin's staff selection, a manager's leave subjects —
 * loaded when the drawer opens; the server checks the person again on save. Paid or unpaid is chosen on purpose: there
 * is no default, because one of the two takes hours off somebody's pay.
 */
export function HourlyLeaveDrawer({ isManager, me, onClose, onCreated }: {
  isManager: boolean
  me: string | null
  onClose: () => void
  onCreated: (leave: HourlyLeave) => void
}) {
  const [people, setPeople] = useState<Person[] | null>(null)
  const [peopleFailed, setPeopleFailed] = useState(false)
  const [person, setPerson] = useState<Person | null>(null)
  const [date, setDate] = useState(companyToday())
  const [from, setFrom] = useState('')
  const [to, setTo] = useState('')
  const [paid, setPaid] = useState<boolean | null>(null)
  const [reason, setReason] = useState('')
  const [tried, setTried] = useState(false)
  const [busy, setBusy] = useState(false)
  const [failure, setFailure] = useState<string | null>(null)
  // A second click lands before React has re-rendered the disabled button — the ref is what stops the second POST.
  const sending = useRef(false)
  const panel = useRef<HTMLElement>(null)
  const pickerInput = useRef<HTMLInputElement>(null)
  const id = useId()

  useEffect(() => {
    let live = true
    void (async () => {
      try {
        let list: Person[]
        if (isManager) {
          const r = await getLeaveSubjects()
          if (r.status !== 200 || !Array.isArray(r.data)) throw new Error('subjects')
          list = r.data.filter((p) => !p.isSelf).map((p) => ({ id: p.id, name: p.fullName, hint: p.locationName ?? p.position }))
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

  // The page behind does not scroll while the drawer is open, and focus starts in it — on the drawer itself until the
  // list of people has loaded, then in the search box.
  useEffect(() => {
    const before = document.body.style.overflow
    document.body.style.overflow = 'hidden'
    panel.current?.focus()
    return () => { document.body.style.overflow = before }
  }, [])
  useEffect(() => {
    if (people !== null && document.activeElement === panel.current) pickerInput.current?.focus()
  }, [people])

  const minutes = minutesBetween(from, to)
  const problems = useMemo(() => {
    const p: Partial<Record<Field, string>> = {}
    if (!person) p.who = 'İşçini seçin.'
    const time = formProblem(from, to, 'xxx')
    if (time) p.time = time
    if (paid === null) p.pay = 'Ödənişli və ya ödənişsiz olduğunu seçin.'
    if (reason.trim().length < 3) p.reason = 'Səbəbi yazın.'
    return p
  }, [person, from, to, paid, reason])
  const shown = tried ? problems : {}

  function close() {
    if (!busy) onClose()
  }

  function focusFirstProblem(p: Partial<Record<Field, string>>) {
    const order: Field[] = ['who', 'time', 'pay', 'reason']
    const first = order.find((f) => p[f])
    if (!first) return
    // «who» is only ever a problem while the picker is showing, so its box is there to take focus.
    const target = first === 'who' ? pickerInput.current : panel.current?.querySelector<HTMLElement>(`[data-field="${first}"]`)
    target?.focus()
  }

  async function submit(e: React.FormEvent) {
    e.preventDefault()
    if (sending.current) return
    setTried(true)
    if (Object.keys(problems).length > 0) {
      focusFirstProblem(problems)
      return
    }
    sending.current = true
    setBusy(true)
    setFailure(null)
    try {
      const r = await createHourlyLeave({ employeeId: person!.id, date, from, to, reason: reason.trim(), isPaid: paid! })
      if ((r.status === 201 || r.status === 200) && r.data && !('error' in r.data)) {
        onCreated(r.data)
        return
      }
      setFailure(errorText(r.data && 'error' in r.data ? r.data.error : undefined))
    } catch {
      setFailure(OFFLINE)
    } finally {
      sending.current = false
      setBusy(false)
    }
  }

  // Tab stays inside the drawer; Escape closes it (the picker's own list takes Escape first, see PersonPicker).
  function onKeyDown(e: React.KeyboardEvent) {
    if (e.key === 'Escape') {
      e.preventDefault()
      close()
      return
    }
    if (e.key !== 'Tab' || !panel.current) return
    const focusable = [...panel.current.querySelectorAll<HTMLElement>(
      'a[href],button:not([disabled]),input:not([disabled]),select:not([disabled]),textarea:not([disabled]),[tabindex]:not([tabindex="-1"])',
    )].filter((el) => el.offsetParent !== null || el === document.activeElement)
    if (focusable.length === 0) return
    const first = focusable[0]!
    const last = focusable[focusable.length - 1]!
    if (e.shiftKey && document.activeElement === first) {
      e.preventDefault()
      last.focus()
    } else if (!e.shiftKey && document.activeElement === last) {
      e.preventDefault()
      first.focus()
    }
  }

  const dirty = person !== null || from !== '' || to !== '' || paid !== null || reason !== ''
  const errId = (f: Field) => `${id}-${f}-err`

  return (
    <>
      {/* A click outside closes an untouched form only — a half-written leave is not lost to a stray click. */}
      <div className="acc-backdrop" onClick={() => { if (!dirty) close() }} aria-hidden="true" />
      <aside
        ref={panel} tabIndex={-1} className="acc-drawer" role="dialog" aria-modal="true" style={{ outline: 'none' }}
        aria-labelledby={`${id}-title`} aria-describedby={`${id}-sub`} onKeyDown={onKeyDown}
      >
        <div className="acc-drawer-head">
          <div>
            <h2 className="acc-drawer-title" id={`${id}-title`}>Saatlıq icazə yaz</h2>
            <p className="acc-drawer-sub" id={`${id}-sub`}>Yazılan icazə dərhal təsdiqlənmiş sayılır.</p>
          </div>
          <button type="button" className="acc-close" onClick={close} aria-label="Bağla" disabled={busy}>
            <IconX width={18} height={18} />
          </button>
        </div>

        <form id={`${id}-form`} className="acc-drawer-body" onSubmit={submit} noValidate>
          <div>
            {peopleFailed ? (
              <>
                <span className="form-label">İşçi</span>
                <div className="field-err" role="alert"><IconX /> İşçi siyahısı yüklənmədi — pəncərəni bağlayıb yenidən açın.</div>
              </>
            ) : person ? (
              <>
                <span className="form-label" id={`${id}-who-lbl`}>İşçi</span>
                <div className="hl-picked" aria-labelledby={`${id}-who-lbl`}>
                  <div>
                    <b>{person.name}</b>
                    {person.hint && <span>{person.hint}</span>}
                  </div>
                  <button
                    type="button" id={`${id}-who-change`} className="btn btn-ghost btn-sm"
                    onClick={() => { setPerson(null); window.setTimeout(() => pickerInput.current?.focus(), 0) }}
                  >
                    Dəyiş
                  </button>
                </div>
              </>
            ) : (
              <PersonPicker
                inputRef={pickerInput} people={people} label="İşçi"
                error={shown.who} errorId={errId('who')}
                onPick={(p) => setPerson(p)}
              />
            )}
          </div>

          <div>
            <label className="form-label" htmlFor={`${id}-date`}>Tarix</label>
            <input
              id={`${id}-date`} className="inp" type="date" value={date}
              min={companyToday(-62)} max={companyToday(365)} onChange={(e) => setDate(e.target.value)}
            />
          </div>

          <div>
            <div className="form-row cols2" style={{ marginBottom: 0 }}>
              <div>
                <label className="form-label" htmlFor={`${id}-from`}>Başlanğıc</label>
                <input
                  id={`${id}-from`} data-field="time" className="inp" type="time" step={300} value={from}
                  aria-invalid={shown.time ? true : undefined} aria-describedby={shown.time ? errId('time') : `${id}-dur`}
                  onChange={(e) => setFrom(e.target.value)}
                />
              </div>
              <div>
                <label className="form-label" htmlFor={`${id}-to`}>Bitmə</label>
                <input
                  id={`${id}-to`} className="inp" type="time" step={300} value={to}
                  aria-invalid={shown.time ? true : undefined} aria-describedby={shown.time ? errId('time') : `${id}-dur`}
                  onChange={(e) => setTo(e.target.value)}
                />
              </div>
            </div>
            <p className="hl-dur" id={`${id}-dur`} aria-live="polite" style={{ margin: '8px 0 0' }}>
              {minutes !== null ? <>Müddət: <b>{durationLabel(minutes)}</b></> : 'Müddət saatları seçəndə hesablanır.'}
            </p>
            {shown.time && <div className="field-err" id={errId('time')}><IconX /> {shown.time}</div>}
          </div>

          <div>
            <span className="form-label" id={`${id}-pay`}>Ödəniş</span>
            <div className="seg" role="group" aria-labelledby={`${id}-pay`} aria-describedby={shown.pay ? errId('pay') : `${id}-pay-note`}>
              <button type="button" data-field="pay" className="seg-btn" aria-pressed={paid === true} onClick={() => setPaid(true)}>Ödənişli</button>
              <button type="button" className="seg-btn" aria-pressed={paid === false} onClick={() => setPaid(false)}>Ödənişsiz</button>
            </div>
            {shown.pay
              ? <div className="field-err" id={errId('pay')}><IconX /> {shown.pay}</div>
              : (
                <p className={`hl-pay-note${paid === false ? ' unpaid' : ''}`} id={`${id}-pay-note`}>
                  {paid === null
                    ? 'Seçin: ödənişli icazə maaşa təsir etmir, ödənişsizin saatları maaşdan çıxılır.'
                    : paid
                      ? 'Bu saatlar ödənişə hesablanır — maaşdan heç nə çıxılmır.'
                      : minutes !== null
                        ? `${durationLabel(minutes)} maaşdan çıxılacaq — günün öz iş saatına nisbətdə.`
                        : 'İcazə saatları maaşdan çıxılacaq — günün öz iş saatına nisbətdə.'}
                </p>
              )}
          </div>

          <div>
            <label className="form-label" htmlFor={`${id}-why`}>Səbəb</label>
            <textarea
              id={`${id}-why`} data-field="reason" className="inp" rows={3} maxLength={500} value={reason}
              aria-invalid={shown.reason ? true : undefined} aria-describedby={shown.reason ? errId('reason') : undefined}
              onChange={(e) => setReason(e.target.value)}
            />
            {shown.reason && <div className="field-err" id={errId('reason')}><IconX /> {shown.reason}</div>}
          </div>

          {failure && <div className="fb fb-err" role="alert"><IconX /><span>{failure}</span></div>}
        </form>

        <div className="acc-drawer-foot">
          <button type="button" className="btn btn-ghost" onClick={close} disabled={busy}>Bağla</button>
          <button type="submit" form={`${id}-form`} className="btn btn-primary" disabled={busy || people === null}>
            {busy ? 'Yazılır…' : 'İcazəni yaz və təsdiqlə'}
          </button>
        </div>
      </aside>
    </>
  )
}

/**
 * A searchable list of people (ARIA combobox + listbox): type a part of a name — any case, with or without «ı/İ» — and
 * pick with the mouse or with ↑ ↓ Enter. Only the first {@link SHOWN} matches are drawn; the rest are counted, so a
 * company of a thousand does not render a thousand rows to show ten.
 */
export function PersonPicker({ people, label, error, errorId, inputRef, onPick }: {
  people: Person[] | null
  label: string
  error?: string
  errorId: string
  inputRef: React.RefObject<HTMLInputElement>
  onPick: (p: Person) => void
}) {
  const [typed, setTyped] = useState('')
  const [open, setOpen] = useState(false)
  const [active, setActive] = useState(0)
  const id = useId()
  const listRef = useRef<HTMLUListElement>(null)

  const matches = useMemo(
    () => (people ?? []).filter((p) => matchesSearch(typed, p.name, p.hint)),
    [people, typed],
  )
  const drawn = matches.slice(0, SHOWN)

  useEffect(() => { setActive(0) }, [typed])
  useEffect(() => {
    listRef.current?.querySelector(`[data-i="${active}"]`)?.scrollIntoView?.({ block: 'nearest' })
  }, [active])

  function pick(p: Person | undefined) {
    if (!p) return
    setOpen(false)
    setTyped('')
    onPick(p)
  }

  function onKeyDown(e: React.KeyboardEvent<HTMLInputElement>) {
    if (e.key === 'ArrowDown') {
      e.preventDefault()
      if (!open) setOpen(true)
      else setActive((a) => Math.min(a + 1, drawn.length - 1))
    } else if (e.key === 'ArrowUp') {
      e.preventDefault()
      setActive((a) => Math.max(a - 1, 0))
    } else if (e.key === 'Enter') {
      if (open && drawn.length > 0) {
        e.preventDefault()
        pick(drawn[active])
      }
    } else if (e.key === 'Escape' && open) {
      // The list closes first; the drawer only on a second Escape.
      e.preventDefault()
      e.stopPropagation()
      setOpen(false)
    }
  }

  const listId = `${id}-list`
  const expanded = open && people !== null

  return (
    <div className="hl-combo">
      <label className="form-label" htmlFor={`${id}-q`}>{label}</label>
      <div className="att-search" style={{ height: 40 }}>
        <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" aria-hidden="true">
          <circle cx="11" cy="11" r="7" /><path d="m20 20-3.5-3.5" />
        </svg>
        <input
          ref={inputRef} id={`${id}-q`} data-field="who" type="text" autoComplete="off" spellCheck={false}
          role="combobox" aria-expanded={expanded} aria-controls={listId} aria-autocomplete="list"
          aria-activedescendant={expanded && drawn.length > 0 ? `${id}-o${active}` : undefined}
          aria-invalid={error ? true : undefined} aria-describedby={error ? errorId : `${id}-hint`}
          placeholder={people === null ? 'Siyahı yüklənir…' : 'Ad və ya soyad yazın'}
          disabled={people === null} value={typed}
          onChange={(e) => { setTyped(e.target.value); setOpen(true) }}
          onClick={() => setOpen(true)}
          onBlur={() => setOpen(false)}
          onKeyDown={onKeyDown}
          style={{ fontSize: 14 }}
        />
      </div>
      {error
        ? <div className="field-err" id={errorId}><IconX /> {error}</div>
        : (
          <p className="muted" id={`${id}-hint`} style={{ fontSize: 11.5, margin: '5px 0 0' }}>
            {people === null ? '' : `${people.length} nəfərdən seçin — ad, soyad və ya filial yazın.`}
          </p>
        )}
      {expanded && (
        <ul className="hl-combo-list" id={listId} role="listbox" aria-label={label} ref={listRef}>
          {drawn.map((p, i) => (
            <li
              key={p.id} id={`${id}-o${i}`} data-i={i} role="option" aria-selected={i === active} className="hl-opt"
              // mousedown, not click: the input's blur would close the list before a click could land.
              onMouseDown={(e) => { e.preventDefault(); pick(p) }}
              onMouseMove={() => { if (i !== active) setActive(i) }}
            >
              <b>{p.name}</b>
              {p.hint && <span>{p.hint}</span>}
            </li>
          ))}
          {matches.length === 0 && <li className="hl-combo-note" role="presentation">Bu adla işçi tapılmadı.</li>}
          {matches.length > SHOWN && (
            <li className="hl-combo-note" role="presentation">
              Daha {matches.length - SHOWN} nəfər — axtarışı dəqiqləşdirin.
            </li>
          )}
        </ul>
      )}
    </div>
  )
}
