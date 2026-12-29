import { useEffect, useMemo, useRef, useState } from 'react'
import { Link, useSearchParams } from 'react-router-dom'
import { getMyLocations, type LocationDto } from '../../api/admin'
import {
  getHrList,
  type HrGapFilter,
  type HrList,
  type HrListRow,
  type HrStatusFilter,
} from '../../api/hr'
import type { MyAccess } from '../../api/me'
import { useAccess } from '../../auth/AccessContext'
import { useAuth } from '../../auth/AuthContext'
import { IconChevronLeft, IconChevronRight, IconPencil, IconSearch, IconUsers, IconX } from '../../components/icons'
import { fmtDate } from '../../lib/format'
import type { Role } from '../../lib/jwt'
import {
  fmtPrior,
  fmtRange,
  fmtSpan,
  GAP_LABEL,
  ordinalAz,
  PRIOR_SOURCE_LABEL,
  STATE_LABEL,
} from '../../lib/serviceLength'
import { HrHowCounted } from './HrHowCounted'

const PAGE_SIZE = 25

/** The three figures over the list, each a filter. The tone says how much a gap costs: a missing hire date moves the
 *  payroll (clay), the rest is still to be filled in (amber). */
const GAP_CARDS: { key: HrGapFilter | null; label: string; tone: string }[] = [
  { key: null, label: 'Hamısı', tone: 'slate' },
  { key: 'noHireDate', label: 'İşə qəbul tarixi yoxdur', tone: 'clay' },
  { key: 'incomplete', label: 'Məlumatı natamam', tone: 'amber' },
]

const STATUS: { key: HrStatusFilter; label: string }[] = [
  { key: 'active', label: 'Aktiv' },
  { key: 'inactive', label: 'Deaktiv' },
  { key: 'all', label: 'Hamısı' },
]

/**
 * What the list may offer to fill in, asked the way the server asks it: a pencil on a value whose save would be
 * refused is a promise the card then breaks. Drawing only — the server still decides every save on its own.
 *
 * Prior service is written by PUT …/prior-service: «hr.profile.manage» company-wide, and never on one's own card (the
 * owner's decision 4). The hire and leaving dates by PUT …/employment-dates: «employees.update» company-wide, the
 * profile's own rule for its dates card. Outside Enforced (Legacy, Shadow) both are the Admin role's.
 */
function hrListRights(role: Role | null, me: string | null, access: MyAccess | null) {
  const held = (key: string) => (access?.mode === 'Enforced'
    ? access.permissions.some((p) => p.key === key && p.company)
    : role === 'Admin')
  const prior = held('hr.profile.manage')
  return {
    prior: (employeeId: string) => prior && employeeId !== me,
    dates: held('employees.update'),
  }
}

/**
 * «HR məlumatları» — the company's people with what their HR card says (HR Faza 1A): the time at the company, the work
 * year and the prior service, and who still has something missing. The company administrator's page, behind the
 * company's HR switch; the server filters, counts and pages, so a company of thousands reads 25 rows at a time.
 *
 * The filters live in the address, so going into a card and coming back finds the list where it was.
 */
export function HrProfilesPage() {
  const [params, setParams] = useSearchParams()
  const search = params.get('q') ?? ''
  const locationId = params.get('loc') ?? ''
  const status = (STATUS.some((s) => s.key === params.get('status')) ? params.get('status') : 'active') as HrStatusFilter
  const gapParam = params.get('gap')
  const gap: HrGapFilter | undefined = gapParam === 'noHireDate' || gapParam === 'incomplete' ? gapParam : undefined
  const page = Math.max(1, Number(params.get('page')) || 1)

  const [typed, setTyped] = useState(search)
  const [list, setList] = useState<HrList | null>(null)
  const [loading, setLoading] = useState(true)
  const [failed, setFailed] = useState(false)
  // 403: the company has no HR module (FeatureDisabled), or this is not the caller's page — said, not drawn as a
  // failed load that «Yenidən yüklə» would never fix.
  const [refused, setRefused] = useState<'feature' | 'forbidden' | null>(null)
  const [branches, setBranches] = useState<LocationDto[]>([])
  const [reload, setReload] = useState(0)
  const { role, employeeId: me } = useAuth()
  const { access } = useAccess()
  const may = hrListRights(role, me, access)

  /** One change of filter: the rest kept, back to the first page. */
  function setFilter(key: string, value: string | null, keepPage = false) {
    setParams((prev) => {
      const next = new URLSearchParams(prev)
      if (value) next.set(key, value)
      else next.delete(key)
      if (!keepPage) next.delete('page')
      return next
    }, { replace: true })
  }

  // The search box answers after a pause in typing, not on every key.
  useEffect(() => {
    if (typed === search) return
    const t = setTimeout(() => setFilter('q', typed.trim() || null), 300)
    return () => clearTimeout(t)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [typed])
  useEffect(() => setTyped(search), [search])

  useEffect(() => {
    void getMyLocations().then((r) => {
      if (r.status === 200 && Array.isArray(r.data)) setBranches(r.data)
    }).catch(() => {})
  }, [])

  // The newest answer wins: a slow reply to an old filter never overwrites a newer one.
  const seq = useRef(0)
  useEffect(() => {
    const mine = ++seq.current
    setLoading(true)
    setFailed(false)
    getHrList({ search, locationId: locationId || undefined, status, gap, page, pageSize: PAGE_SIZE })
      .then((r) => {
        if (mine !== seq.current) return
        if (r.status === 200 && r.data && 'items' in r.data) {
          setList(r.data)
          setRefused(null)
        } else if (r.status === 403) {
          const code = r.data && typeof r.data === 'object' && 'error' in r.data ? r.data.error : ''
          setRefused(code === 'FeatureDisabled' ? 'feature' : 'forbidden')
        } else setFailed(true)
      })
      .catch(() => {
        if (mine === seq.current) setFailed(true)
      })
      .finally(() => {
        if (mine === seq.current) setLoading(false)
      })
  }, [search, locationId, status, gap, page, reload])

  const filtered = !!(search || locationId || status !== 'active' || gap)
  const pages = list ? Math.max(1, Math.ceil(list.total / PAGE_SIZE)) : 1
  const first = list && list.total > 0 ? (page - 1) * PAGE_SIZE + 1 : 0
  const last = list ? Math.min(list.total, page * PAGE_SIZE) : 0

  const counts = list?.counts
  const countOf = useMemo(() => (key: HrGapFilter | null) =>
    !counts ? undefined : key === 'noHireDate' ? counts.noHireDate : key === 'incomplete' ? counts.incomplete : counts.all,
  [counts])

  if (refused) {
    return (
      <div className="hrs hrp-page">
        <div className="hrs-box">
          <div className="hrs-empty" style={{ borderTop: 0 }}>
            <span className="hrs-empty-ic"><IconUsers /></span>
            <h1 className="hrs-empty-t" style={{ margin: 0 }}>
              {refused === 'feature' ? 'HR modulu bu şirkət üçün açılmayıb' : 'Bu səhifə sizin üçün açıq deyil'}
            </h1>
            <div className="hrs-empty-s">
              {refused === 'feature'
                ? 'Modulu QRLog dəstək xidməti açır. Açılana qədər məlumatlar heç yerdə göstərilmir.'
                : 'HR məlumatlarına yalnız şirkət administratoru baxa bilər.'}
            </div>
          </div>
        </div>
      </div>
    )
  }

  return (
    <div className="hrs hrp-page">
      <div className="att-head hrp-head">
        <div>
          <h1 className="att-title" id="hrp-list-title">HR məlumatları</h1>
          <p className="hrp-sub">
            Hər işçinin şirkətdə müddəti, iş ili və əvvəlki iş stajı{list ? `, ${fmtDate(list.asOf)} tarixinə` : ''}.
          </p>
          <HrHowCounted />
        </div>
      </div>

      {/* The counts are the filter: one tap shows who is missing what, a second tap on the same card shows everybody
          again. Drawn before the first answer too, so the page does not jump when the figures arrive. */}
      <div className="hrs-strip hrp-kpis" role="group" aria-label="Məlumatın tamlığı">
        {GAP_CARDS.map((c) => {
          const n = countOf(c.key)
          const on = (gap ?? null) === c.key
          return (
            <button
              key={c.key ?? 'all'}
              type="button"
              className={`hrs-kpi hrs-t-${c.tone}`}
              aria-pressed={on}
              onClick={() => setFilter('gap', on ? null : c.key)}
            >
              <span className="hrs-kpi-v">
                {n ?? <span className="hrs-sk hrp-kpi-sk" aria-hidden="true" />}
              </span>
              <span className="hrs-kpi-l"><i className="hrs-dot" aria-hidden="true" />{c.label}</span>
            </button>
          )
        })}
      </div>

      <section className="hrs-box" aria-labelledby="hrp-list-title">
        <div className="hrs-tools hrp-tools">
          <label className="hrs-search">
            <IconSearch />
            <span className="hrp-sr">Axtarış</span>
            <input
              className="inp"
              type="search"
              value={typed}
              placeholder="Ad, soyad və ya vəzifə"
              onChange={(e) => setTyped(e.target.value)}
            />
          </label>
          <label className="hrs-locsel">
            <span className="hrp-sr">Filial</span>
            <select className="inp" value={locationId} onChange={(e) => setFilter('loc', e.target.value || null)}>
              <option value="">Bütün filiallar</option>
              {branches.map((b) => <option key={b.id} value={b.id}>{b.name}</option>)}
            </select>
          </label>
          <div className="hrs-seg" role="group" aria-label="Hesab">
            {STATUS.map((s) => (
              <button
                key={s.key}
                type="button"
                aria-pressed={status === s.key}
                onClick={() => setFilter('status', s.key === 'active' ? null : s.key)}
              >
                {s.label}
              </button>
            ))}
          </div>
        </div>
        {failed && (
          <div className="hrp-fail">
            <div className="fb fb-err" role="alert">
              <IconX />
              <span>Siyahı yüklənmədi — bağlantını yoxlayıb yenidən cəhd edin.</span>
            </div>
            <button type="button" className="btn btn-sm" onClick={() => setReload((n) => n + 1)}>Yenidən yüklə</button>
          </div>
        )}

        {!list && loading && !failed && <Skeleton />}

        {list && list.items.length === 0 && !loading && (
          <div className="hrs-empty">
            <span className="hrs-empty-ic"><IconUsers /></span>
            {gap && !search && !locationId ? (
              <>
                <div className="hrs-empty-t">Hamının məlumatı tamdır</div>
                <div className="hrs-empty-s">Bu filtrdə göstəriləcək işçi qalmayıb.</div>
              </>
            ) : (
              <>
                <div className="hrs-empty-t">Bu seçimə uyğun işçi yoxdur</div>
                <div className="hrs-empty-s">Axtarışı və ya filtrləri dəyişin.</div>
              </>
            )}
            {filtered && (
              <button type="button" className="btn btn-sm" onClick={() => { setTyped(''); setParams(new URLSearchParams(), { replace: true }) }}>
                Filtrləri sıfırla
              </button>
            )}
          </div>
        )}

        {list && list.items.length > 0 && (
          <div className={`hrp-rows${loading ? ' hrs-stale' : ''}`} aria-busy={loading || undefined}>
            <div className="hrp-lh" aria-hidden="true">
              <span>İşçi</span>
              <span>Filial</span>
              <span>İşə qəbul</span>
              <span>Şirkətdə müddət</span>
              <span>İş ili</span>
              <span>Əvvəlki iş stajı</span>
            </div>
            <ul className="hrp-list">
              {list.items.map((row) => (
                <Row key={row.id} row={row} mayDates={may.dates} mayPrior={may.prior(row.id)} own={row.id === me} />
              ))}
            </ul>
          </div>
        )}

        {list && list.total > 0 && (
          <footer className="hrs-pf">
            <span className="hrs-pf-n"><b>{first}–{last}</b> / {list.total}</span>
            {pages > 1 && (
              <div className="hrs-pager">
                <button
                  type="button"
                  className="btn btn-sm"
                  aria-label="Əvvəlki səhifə"
                  disabled={page <= 1 || loading}
                  onClick={() => setFilter('page', page - 1 > 1 ? String(page - 1) : null, true)}
                >
                  <IconChevronLeft />
                </button>
                <span className="hrs-pg">{page} / {pages}</span>
                <button
                  type="button"
                  className="btn btn-sm"
                  aria-label="Növbəti səhifə"
                  disabled={page >= pages || loading}
                  onClick={() => setFilter('page', String(page + 1), true)}
                >
                  <IconChevronRight />
                </button>
              </div>
            )}
          </footer>
        )}
      </section>
    </div>
  )
}

/**
 * One person. A missing value is said once, in its own column — as the link that goes and fills it in where the
 * viewer may (hrListRights), as plain text where they may not: no pencil on a field whose save would be refused.
 */
function Row({ row, mayDates, mayPrior, own }: { row: HrListRow; mayDates: boolean; mayPrior: boolean; own: boolean }) {
  // Only what no column says over the row: the account and the employment state.
  const tags: { text: string; tone: string }[] = []
  if (!row.isActive) tags.push({ text: 'Deaktiv hesab', tone: 'slate' })
  const state = STATE_LABEL[row.state]
  if (state) tags.push({ text: state, tone: row.state === 'Left' ? 'slate' : 'blue' })

  const card = `/admin/employees/${row.id}`
  const year = row.workYear
  return (
    <li className="hrp-row">
      <div className="hrp-who">
        <div className="hrs-name">
          <Link className="hrs-lnk" to={`${card}#hr`}>{row.fullName}</Link>
        </div>
        <div className="hrs-meta">
          {row.position ?? 'Vəzifə yazılmayıb'}
          {row.locationName && <span className="hrp-m-loc"> · {row.locationName}</span>}
        </div>
        {tags.length > 0 && (
          <div className="hrp-tags">
            {tags.map((t) => <span key={t.text} className={`hrs-chip hrs-t-${t.tone}`}>{t.text}</span>)}
          </div>
        )}
      </div>
      <Cell cls="loc" k="Filial">{row.locationName ?? <span className="hrs-none">—</span>}</Cell>
      <Cell cls="hire" k="İşə qəbul">
        {row.hireDate
          ? fmtDate(row.hireDate)
          : mayDates
            ? <FixLink to={`${card}#employment`} text="Yoxdur" what={`${row.fullName}: işə qəbul tarixini yaz`} />
            : <span className="hrp-miss">Yoxdur</span>}
      </Cell>
      <Cell cls="time" k="Şirkətdə müddət">
        {row.gaps.includes('Dates') ? (
          mayDates
            ? <FixLink to={`${card}#employment`} text={GAP_LABEL.Dates} what={`${row.fullName}: tarixləri yoxla`} />
            : <span className="hrp-miss">{GAP_LABEL.Dates}</span>
        ) : row.timeAtCompany ? (
          <>
            {fmtSpan(row.timeAtCompany)}
            {row.state === 'Left' && row.terminationDate && <small>{fmtDate(row.terminationDate)} tarixinədək</small>}
          </>
        ) : <span className="hrs-none">—</span>}
      </Cell>
      <Cell cls="year" k="İş ili">
        {year ? (
          <>
            {ordinalAz(year.number)}
            <small>{fmtRange(year.start, year.end)}</small>
          </>
        ) : <span className="hrs-none">—</span>}
      </Cell>
      <Cell cls="prior" k="Əvvəlki iş stajı">
        {row.priorService ? (
          <>
            {fmtPrior(row.priorService)}
            <small>{PRIOR_SOURCE_LABEL[row.priorService.source]}</small>
          </>
        ) : mayPrior ? (
          <FixLink to={`${card}#hr-prior`} text="Məlum deyil" what={`${row.fullName}: əvvəlki iş stajını daxil et`} />
        ) : (
          <>
            <span className="hrp-miss">Məlum deyil</span>
            {/* Without it the one row with no pencil looks like a fault: one's own card is another admin's to fill. */}
            {own && <small>Öz kartınız — başqa administrator daxil edir</small>}
          </>
        )}
      </Cell>
    </li>
  )
}

/**
 * A missing value that is also the way to fill it in: it opens the card at that very field. Read aloud it names the
 * person and the job, since a list of «Yoxdur» links would otherwise all sound the same.
 */
function FixLink({ to, text, what }: { to: string; text: string; what: string }) {
  return (
    <Link className="hrp-fix" to={to}>
      <span>{text}</span>
      <IconPencil aria-hidden="true" />
      <span className="hrp-sr"> — {what}</span>
    </Link>
  )
}

function Cell({ cls, k, children }: { cls: string; k: string; children: React.ReactNode }) {
  return (
    <div className={`hrp-c hrp-c-${cls}`}>
      <span className="hrp-k">{k}</span>
      <span className="hrp-v">{children}</span>
    </div>
  )
}

function Skeleton() {
  return (
    <div aria-hidden="true" style={{ borderTop: '1px solid var(--c100)' }}>
      {[0, 1, 2, 3, 4].map((i) => (
        <div className="hrs-skrow" key={i}>
          <div>
            <span className="hrs-sk" style={{ width: '40%', height: 13 }} />
            <span className="hrs-sk" style={{ width: '25%', height: 11 }} />
          </div>
          <span className="hrs-sk" style={{ width: 90, height: 13 }} />
        </div>
      ))}
    </div>
  )
}
