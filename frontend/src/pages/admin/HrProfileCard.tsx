import { useCallback, useEffect, useRef, useState } from 'react'
import {
  getHrCard,
  getHrHistory,
  HR_REASON_MAX,
  PRIOR_YEARS_MAX,
  setPriorService,
  type HrCard,
  type HrError,
  type HrHistoryItem,
  type PriorService,
  type PriorServiceSource,
} from '../../api/hr'
import { IconPencil, IconX } from '../../components/icons'
import { fmtDate } from '../../lib/format'
import {
  fmtPrior,
  fmtRange,
  fmtSpan,
  fmtStamp,
  fmtStampDate,
  isZero,
  ordinalAz,
  PRIOR_SOURCE_LABEL,
  PRIOR_SOURCES,
  priorFormError,
} from '../../lib/serviceLength'
import { HistoryToggle } from './HistoryToggle'
import { HrHowCounted } from './HrHowCounted'

const ERROR_TEXT: Record<string, string> = {
  PriorServiceOutOfRange: `İl 0–${PRIOR_YEARS_MAX}, ay 0–11, gün 0–30 aralığında olmalıdır`,
  PriorServiceSourceInvalid: 'Stajın götürüldüyü sənədi seçin',
  ReasonRequired: 'Dəyişikliyin səbəbini yazın — hər dəyişiklik jurnala yazılır',
  ReasonTooLong: `Səbəb ${HR_REASON_MAX} simvoldan uzun ola bilməz`,
  VersionConflict: 'Bu məlumatı başqa administrator indicə dəyişib. Son vəziyyət yükləndi — yoxlayıb yenidən yadda saxlayın.',
  OwnHrProfile: 'Öz HR məlumatlarınızı dəyişə bilməzsiniz — bunu başqa administrator edir',
  PanelOnlyAccount: 'Yalnız panel hesabı HR uçotuna düşmür',
  EmployeeNotFound: 'İşçi tapılmadı',
  FeatureDisabled: 'HR modulu bu şirkət üçün bağlıdır',
}

type Mode = 'view' | 'edit' | 'clear'

/**
 * «HR məlumatları» on a person's profile (HR Faza 1A): what follows from the hire and leaving dates — the time at the
 * company and the work year — and the prior service, entered from a document.
 *
 * The dates themselves are not repeated here: they are on «Əmək müddəti» right above, the one place they are edited and
 * the one that already warns when the hire date is missing; this card reloads when they change there. Nothing on it is
 * derived from the account — a switched-off account is not a person who left — and with no hire date nothing is
 * computed at all.
 *
 * The two lengths are shown side by side and never added together: the time at the company is calendar time, for
 * information, and the service a leave is counted from is the leave rules' to define. How each figure is counted is
 * one tap away under «Necə hesablanır?», not a paragraph read on every visit.
 *
 * The form opens in place, under the figures it changes, and starts with whose record it is — name, position, branch —
 * because the page above it may be scrolled out of sight by then. Reached as …#hr-prior (the HR list's «Məlum deyil»),
 * it opens by itself on the first field.
 */
export function HrProfileCard({
  employeeId,
  hireDate,
  terminationDate,
  fullName,
  position,
  locationName,
}: {
  employeeId: string
  /** The dates as the profile holds them — a change there reloads the card. */
  hireDate: string | null | undefined
  terminationDate: string | null | undefined
  /** Whose card it is, said again at the head of the form. */
  fullName?: string | null
  position?: string | null
  locationName?: string | null
}) {
  const [card, setCard] = useState<HrCard | null>(null)
  const [state, setState] = useState<'loading' | 'ready' | 'failed' | 'hidden'>('loading')
  const [history, setHistory] = useState<HrHistoryItem[] | null>(null)
  const [showAll, setShowAll] = useState(false)

  const [mode, setMode] = useState<Mode>('view')
  const [years, setYears] = useState('')
  const [months, setMonths] = useState('')
  const [days, setDays] = useState('')
  const [none, setNone] = useState(false)
  const [source, setSource] = useState<PriorServiceSource | null>(null)
  const [reason, setReason] = useState('')
  const [busy, setBusy] = useState(false)
  const [err, setErr] = useState<string | null>(null)
  const [reasonMissing, setReasonMissing] = useState(false)
  const [saved, setSaved] = useState(false)
  const root = useRef<HTMLElement>(null)
  const formRef = useRef<HTMLDivElement>(null)
  const editBtn = useRef<HTMLButtonElement>(null)
  // Where the keyboard goes after the form opens or closes: the button that opened it is gone from the page by then,
  // and focus left on nothing drops a keyboard or screen-reader user back at the top of the document.
  const focusNext = useRef<'form' | 'button' | null>(null)

  const load = useCallback(async () => {
    try {
      const r = await getHrCard(employeeId)
      if (r.status === 200 && r.data && 'tracked' in r.data) {
        setCard(r.data)
        setState('ready')
        return
      }
      // The module switched off, or not this caller's to read: the card is not offered at all.
      setState(r.status === 403 || r.status === 404 ? 'hidden' : 'failed')
    } catch {
      setState('failed')
    }
  }, [employeeId])

  const loadHistory = useCallback(async () => {
    try {
      const r = await getHrHistory(employeeId)
      setHistory(r.status === 200 && Array.isArray(r.data) ? r.data : null)
    } catch {
      setHistory(null)
    }
  }, [employeeId])

  useEffect(() => {
    void load()
  }, [load, hireDate, terminationDate])

  useEffect(() => {
    void loadHistory()
  }, [loadHistory])

  useEffect(() => {
    if (focusNext.current === 'form' && mode !== 'view') {
      focusNext.current = null
      formRef.current?.scrollIntoView?.({ block: 'nearest' })
      formRef.current?.querySelector<HTMLElement>('input:not(:disabled), textarea:not(:disabled)')?.focus({ preventScroll: true })
    } else if (focusNext.current === 'button' && mode === 'view') {
      focusNext.current = null
      editBtn.current?.focus()
    }
  }, [mode])

  // Opened from the HR list: …#hr brings the card into view once it is there; …#hr-prior — «Məlum deyil» in the list —
  // also opens the form, if there is still nothing entered and this caller may enter it.
  const arrived = useRef(false)
  useEffect(() => {
    if (state !== 'ready' || !card || arrived.current) return
    const hash = window.location.hash
    if (hash !== '#hr' && hash !== '#hr-prior') return
    arrived.current = true
    root.current?.scrollIntoView?.({ block: 'start' })
    if (hash === '#hr-prior' && card.tracked && card.canEdit && !card.priorService) startEdit(null)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [state, card])

  function startEdit(prior: PriorService | null) {
    setYears(prior ? String(prior.years) : '')
    setMonths(prior ? String(prior.months) : '')
    setDays(prior ? String(prior.days) : '')
    setNone(!!prior && isZero(prior))
    setSource(prior?.source ?? null)
    setReason('')
    setErr(null)
    setReasonMissing(false)
    setSaved(false)
    focusNext.current = 'form'
    setMode('edit')
  }

  function cancel() {
    focusNext.current = 'button'
    setMode('view')
    setErr(null)
    setReasonMissing(false)
  }

  if (state === 'hidden') return null

  const titleId = `hrp-title-${employeeId}`

  if (state !== 'ready' || !card) {
    return (
      <section className="card card-pad hrp-card" aria-labelledby={titleId}>
        <h2 className="card-title hrp-title" id={titleId}>HR məlumatları</h2>
        {state === 'failed' ? (
          <div className="hrp-fail-row">
            <div className="fb fb-err" role="alert">
              <IconX />
              <span>HR məlumatları yüklənmədi — bağlantını yoxlayıb yenidən cəhd edin.</span>
            </div>
            <button type="button" className="btn btn-sm" onClick={() => { setState('loading'); void load() }}>
              Yenidən yüklə
            </button>
          </div>
        ) : (
          <div className="hrp-tiles" aria-busy="true">
            {[0, 1, 2].map((i) => (
              <div key={i} className="hrp-tile">
                <span className="hrs-sk" style={{ width: '45%', height: 12 }} />
                <span className="hrs-sk" style={{ width: '70%', height: 22, marginTop: 10 }} />
              </div>
            ))}
          </div>
        )}
      </section>
    )
  }

  const prior = card.priorService
  const formPrior: PriorService | null = none
    ? (source ? { years: 0, months: 0, days: 0, source } : null)
    : (source && !priorFormError(years, months, days, PRIOR_YEARS_MAX)
      ? { years: Number(years), months: Number(months), days: Number(days), source }
      : null)
  const dirty = mode === 'clear'
    ? prior !== null
    : !formPrior || !prior || formPrior.years !== prior.years || formPrior.months !== prior.months
      || formPrior.days !== prior.days || formPrior.source !== prior.source

  async function save() {
    if (!card) return
    let value: PriorService | null = null
    if (mode === 'edit') {
      const wrong = none ? null : priorFormError(years, months, days, PRIOR_YEARS_MAX)
      if (wrong) {
        setErr(wrong)
        return
      }
      if (!source) {
        setErr(ERROR_TEXT.PriorServiceSourceInvalid!)
        return
      }
      value = none
        ? { years: 0, months: 0, days: 0, source }
        : { years: Number(years), months: Number(months), days: Number(days), source }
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
    try {
      const r = await setPriorService(employeeId, value, why, card.version)
      if (r.status === 200 && r.data && 'tracked' in r.data) {
        setCard(r.data)
        focusNext.current = 'button'
        setMode('view')
        setSaved(true)
        setReason('')
        void loadHistory()
        return
      }
      const body = r.data && typeof r.data === 'object' && 'error' in r.data ? (r.data as HrError) : null
      const code = body?.error ?? ''
      if (code === 'VersionConflict') {
        // Somebody else saved the card since it was read: show theirs, keep this form for a second look.
        await load()
        void loadHistory()
      }
      if (code === 'ReasonRequired' || code === 'ReasonTooLong') setReasonMissing(true)
      setErr(ERROR_TEXT[code] ?? (r.status === 403 ? 'İcazəniz yoxdur' : 'Yadda saxlanmadı — yenidən cəhd edin'))
    } catch {
      setErr('Bağlantı alınmadı — internet bağlantısını yoxlayıb yenidən cəhd edin')
    } finally {
      setBusy(false)
    }
  }

  // The newest change first and on its own; the rest behind one button. The server sends them newest first already —
  // sorted again here so the order never rests on that.
  const sorted = history ? [...history].sort((a, b) => Date.parse(b.atUtc) - Date.parse(a.atUtc)) : null
  const shown = sorted && !showAll ? sorted.slice(0, 1) : sorted
  const histId = `hrp-hist-${employeeId}`
  const formTitleId = `hrp-form-t-${employeeId}`

  return (
    <section ref={root} id="hr" className="card card-pad hrp-card" aria-labelledby={titleId}>
      <div className="hrp-card-head">
        <h2 className="card-title hrp-title" id={titleId}>HR məlumatları</h2>
        {card.tracked && <span className="hrp-asof">{fmtDate(card.asOf)} tarixinə</span>}
      </div>
      {!card.tracked && (
        <p className="hrp-quiet">
          Bu hesab yalnız panel üçündür və HR uçotuna düşmür: onun üçün müddət hesablanmır, staj daxil edilmir.
        </p>
      )}

      {card.tracked && (
        <>
          <div className="hrp-tiles">
            <TimeTile card={card} />
            <YearTile card={card} />
            <div id="hr-prior" className={`hrp-tile${prior ? '' : ' is-warn'}`}>
              <div className="hrp-tile-l">Əvvəlki iş stajı</div>
              <div className="hrp-tile-v">{fmtPrior(prior)}</div>
              <div className="hrp-tile-s">
                {prior ? (
                  <>
                    {PRIOR_SOURCE_LABEL[prior.source]}
                    {card.confirmedAtUtc && (
                      <span className="hrp-by">
                        Təsdiqlədi: {card.confirmedByName ?? 'silinmiş hesab'}, {fmtStampDate(card.confirmedAtUtc)}
                      </span>
                    )}
                  </>
                ) : 'Sənəd əsasında daxil edilməyib'}
              </div>
            </div>
          </div>
          <HrHowCounted onCard />

          {saved && mode === 'view' && (
            <div className="fb fb-ok hrp-fb" role="status">
              <span>Yadda saxlanıldı və jurnala yazıldı</span>
            </div>
          )}

          {mode === 'view' && card.canEdit && (
            <div className="hrp-actions">
              <button ref={editBtn} type="button" className="btn btn-sm" onClick={() => startEdit(prior)}>
                <IconPencil aria-hidden="true" />
                {prior ? 'Əvvəlki stajı dəyiş' : 'Əvvəlki stajı daxil et'}
              </button>
            </div>
          )}
          {mode === 'view' && card.isSelf && (
            <p className="hrp-quiet">Öz HR məlumatlarınızı dəyişə bilməzsiniz — bunu başqa administrator edir.</p>
          )}

          {mode !== 'view' && (
            <div ref={formRef} className="hrp-form" role="group" aria-labelledby={formTitleId}>
              <div className="hrp-form-head">
                <h3 className="hrp-form-t" id={formTitleId}>
                  {mode === 'clear'
                    ? 'Əvvəlki iş stajını «Məlum deyil» et'
                    : prior ? 'Əvvəlki iş stajını dəyiş' : 'Əvvəlki iş stajını daxil et'}
                </h3>
                {fullName && (
                  <p className="hrp-form-who">
                    <b>{fullName}</b>
                    {(position || locationName) && <span>{[position, locationName].filter(Boolean).join(' · ')}</span>}
                  </p>
                )}
              </div>
              {mode === 'edit' ? (
                <>
                  <fieldset className="hrp-fs">
                    <legend className="form-label">Əvvəlki iş stajı (sənəddə yazıldığı kimi)</legend>
                    <div className="hrp-ymd">
                      <NumberField id={`hrp-y-${employeeId}`} label="İl" value={none ? '0' : years} disabled={none || busy} onChange={setYears} max={PRIOR_YEARS_MAX} />
                      <NumberField id={`hrp-m-${employeeId}`} label="Ay" value={none ? '0' : months} disabled={none || busy} onChange={setMonths} max={11} />
                      <NumberField id={`hrp-d-${employeeId}`} label="Gün" value={none ? '0' : days} disabled={none || busy} onChange={setDays} max={30} />
                    </div>
                    <label className="hrp-check">
                      <input
                        type="checkbox"
                        checked={none}
                        disabled={busy}
                        onChange={(e) => { setNone(e.target.checked); setErr(null) }}
                      />
                      Əvvəlki iş stajı yoxdur
                    </label>
                  </fieldset>
                  <div>
                    <div className="form-label" id={`hrp-src-${employeeId}`}>Sənəd</div>
                    <div className="seg hrp-src" role="group" aria-labelledby={`hrp-src-${employeeId}`}>
                      {PRIOR_SOURCES.map((s) => (
                        <button
                          key={s}
                          type="button"
                          className="seg-btn"
                          aria-pressed={source === s}
                          disabled={busy}
                          onClick={() => { setSource(s); setErr(null) }}
                        >
                          {PRIOR_SOURCE_LABEL[s]}
                        </button>
                      ))}
                    </div>
                  </div>
                </>
              ) : (
                <div className="fb fb-warn hrp-fb hrp-fb-warn">
                  <span>Əvvəlki iş stajı «Məlum deyil» kimi qeyd ediləcək. İndiki dəyər tarixçədə qalır.</span>
                </div>
              )}
              <div>
                <label className="form-label" htmlFor={`hrp-reason-${employeeId}`}>Dəyişikliyin səbəbi (məcburi)</label>
                <textarea
                  id={`hrp-reason-${employeeId}`}
                  className="inp"
                  rows={2}
                  maxLength={HR_REASON_MAX}
                  value={reason}
                  disabled={busy}
                  aria-invalid={reasonMissing && !reason.trim() ? true : undefined}
                  placeholder="məs. əmək kitabçası yoxlanıldı, ƏMAS çıxarışı №…, səhv daxil edilmişdi"
                  onChange={(e) => { setReason(e.target.value); setReasonMissing(false) }}
                />
                <div className="hrp-count">{reason.length}/{HR_REASON_MAX}</div>
              </div>
              {err && (
                <div className="fb fb-err hrp-fb" role="alert">
                  <IconX />
                  <span>{err}</span>
                </div>
              )}
              <div className="hrp-actions">
                <button type="button" className="btn btn-primary btn-sm" onClick={save} disabled={busy || !dirty}>
                  {busy ? 'Saxlanılır…' : mode === 'clear' ? 'Təsdiqlə' : 'Yadda saxla'}
                </button>
                <button type="button" className="btn btn-ghost btn-sm" onClick={cancel} disabled={busy}>Ləğv et</button>
                {mode === 'edit' && prior && (
                  <button
                    type="button"
                    className="btn btn-ghost btn-sm hrp-push"
                    onClick={() => { focusNext.current = 'form'; setMode('clear'); setErr(null) }}
                    disabled={busy}
                  >
                    «Məlum deyil» kimi qeyd et
                  </button>
                )}
              </div>
            </div>
          )}
        </>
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
                <div>Əvvəlki iş stajı: {describe(c.from)} → <b>{describe(c.to)}</b></div>
                <div className="hrp-hist-r">Səbəb: {c.reason}</div>
              </li>
            ))}
          </ul>
          {sorted.length > 1 && (
            <HistoryToggle open={showAll} older={sorted.length - 1} controls={histId} onToggle={() => setShowAll((v) => !v)} />
          )}
        </div>
      )}
    </section>
  )
}

function describe(p: PriorService | null): string {
  return p ? `${fmtPrior(p)} (${PRIOR_SOURCE_LABEL[p.source]})` : 'Məlum deyil'
}

const TIME_NOTE: Record<string, string> = {
  Left: 'İşdən çıxma tarixində dayanıb',
  NotStarted: 'İşə qəbul tarixi hələ gəlməyib',
  NoHireDate: 'İşə qəbul tarixi yoxdur',
  DatesInconsistent: 'İşdən çıxma tarixi işə qəbuldan əvvəldir — tarixləri yoxlayın',
}

function TimeTile({ card }: { card: HrCard }) {
  const time = card.timeAtCompany
  // A missing hire date is already the warning on «Əmək müddəti» right above, next to the field that fixes it; said
  // in amber here too it would be the same news twice. Dates that contradict each other are this card's own finding.
  const warn = card.state === 'DatesInconsistent'
  return (
    <div className={`hrp-tile${warn ? ' is-warn' : ''}`}>
      <div className="hrp-tile-l">Şirkətdə müddət</div>
      <div className="hrp-tile-v">{time ? fmtSpan(time) : '—'}</div>
      <div className="hrp-tile-s">{TIME_NOTE[card.state ?? ''] ?? 'Təqvim müddəti, hər iki gün daxil'}</div>
    </div>
  )
}

function YearTile({ card }: { card: HrCard }) {
  const year = card.workYear
  return (
    <div className="hrp-tile">
      <div className="hrp-tile-l">{card.state === 'Left' ? 'Son iş ili' : 'Cari iş ili'}</div>
      <div className="hrp-tile-v">{year ? `${ordinalAz(year.number)} il` : '—'}</div>
      <div className="hrp-tile-s">
        {year
          ? <>{fmtRange(year.start, year.end)}{year.endsAtTermination && card.state !== 'Left' ? ' · işdən çıxma ilə bitir' : ''}</>
          : 'Hesablanmır'}
      </div>
    </div>
  )
}

function NumberField({ id, label, value, disabled, onChange, max }: {
  id: string
  label: string
  value: string
  disabled: boolean
  onChange: (v: string) => void
  max: number
}) {
  return (
    <div className="hrp-num">
      <label htmlFor={id}>{label}</label>
      <input
        id={id}
        className="inp"
        inputMode="numeric"
        autoComplete="off"
        maxLength={2}
        aria-describedby={`${id}-max`}
        value={value}
        disabled={disabled}
        onChange={(e) => onChange(e.target.value.replace(/[^0-9]/g, ''))}
      />
      <span id={`${id}-max`} className="hrp-max">0–{max}</span>
    </div>
  )
}
