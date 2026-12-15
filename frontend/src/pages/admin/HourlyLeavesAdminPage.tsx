import { useCallback, useEffect, useId, useMemo, useRef, useState } from 'react'
import { useAuth } from '../../auth/AuthContext'
import { useHolds, useScopedRole } from '../../auth/AccessContext'
import { EmployeeLink } from '../../components/EmployeeLink'
import { IconCheck, IconChevronDown, IconClock, IconSearch, IconX } from '../../components/icons'
import { getMyLocations } from '../../api/admin'
import { getStructures } from '../../api/access'
import {
  approveHourlyLeave, getHourlyLeaveSummary, getHourlyLeaves, HOURLY_LEAVE_PAGE, rejectHourlyLeave, revokeHourlyLeave,
  type HourlyLeave, type HourlyLeaveListParams, type HourlyLeaveStatus, type HourlyLeaveSummary,
} from '../../api/hourlyLeave'
import { dateLabel, durationLabel, errorText, STATUS_LABEL, unpaidPayNote } from '../../lib/hourlyLeave'
import { fmtDateTime } from '../../lib/format'
import { listFailureText } from '../../lib/listFailure'
import { HourlyLeaveDrawer } from './HourlyLeaveDrawer'

type Filter = HourlyLeaveStatus | 'all'
type Kind = 'approve' | 'reject' | 'revoke'
type Pay = '' | 'paid' | 'unpaid'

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

const OFFLINE = 'Bağlantı alınmadı. Yenidən cəhd edin.'
/** The filters a desk entry switches to, so the leave it just granted is in the list it lands on. */
const APPROVED_ONLY = ['Approved', '', '', '', '', '', ''].join('|')

interface Toast { title: string; detail?: string }

/**
 * «Saatlıq icazələr» — the requests that wait on a manager, and the record of what was decided.
 *
 * Who sees what is the server's answer: an administrator the whole company, a branch manager their own branches'
 * people and never themself. Every filter is sent to the server and narrows that reach; none widens it. Deciding is
 * «leaves.manage»; an observer reads the list only. One's own request is shown and never offered for a decision —
 * the server refuses it anyway (OwnLeave).
 *
 * The figures a decision moves — worked, leave and payable hours — are worked out by the server for the day; this
 * screen never computes them, so it cannot disagree with the report. The three figures at the top are the server's
 * too (GET …/summary), within the same reach.
 *
 * A reason is somebody's private matter: it is not a column. It shows when a row is opened, and beside a decision.
 */
export function HourlyLeavesAdminPage() {
  const role = useScopedRole('leaves.view')
  const isManager = role === 'Manager'
  const isAdmin = role === 'Admin'
  const mayManage = useHolds('leaves.manage', true)
  const { employeeId: me } = useAuth()

  const [status, setStatus] = useState<Filter>('Pending')
  const [from, setFrom] = useState('')
  const [to, setTo] = useState('')
  const [search, setSearch] = useState('')
  const [q, setQ] = useState('')
  const [structureId, setStructureId] = useState('')
  const [locationId, setLocationId] = useState('')
  const [pay, setPay] = useState<Pay>('')

  const [rows, setRows] = useState<HourlyLeave[] | null>(null)
  const [loading, setLoading] = useState(true)
  // The list comes a page at a time (HOURLY_LEAVE_PAGE); a full page means the server may have more.
  const [hasMore, setHasMore] = useState(false)
  const [moreBusy, setMoreBusy] = useState(false)
  const [moreFailed, setMoreFailed] = useState(false)
  const moreSending = useRef(false)
  const [failure, setFailure] = useState<string | null>(null)
  const [switchedOff, setSwitchedOff] = useState(false)
  const [summary, setSummary] = useState<HourlyLeaveSummary | null | 'failed'>(null)
  const [branches, setBranches] = useState<{ id: string; name: string }[]>([])
  const [structures, setStructures] = useState<{ id: string; name: string; locations: string[] }[]>([])

  const [notice, setNotice] = useState<string | null>(null)
  const [toast, setToast] = useState<Toast | null>(null)
  const [deciding, setDeciding] = useState<{ id: string; kind: Kind } | null>(null)
  const [opened, setOpened] = useState<string | null>(null)
  const [drawer, setDrawer] = useState(false)
  const [moreFilters, setMoreFilters] = useState(false)
  // The leave a desk entry just wrote: marked in the «Təsdiqlənib» list the page switches to, until a filter changes.
  const [created, setCreated] = useState<HourlyLeave | null>(null)
  // Set when the page itself changes the filters for a desk entry, so that change does not unmark the new row.
  const keepCreated = useRef(false)
  const focusedNew = useRef<string | null>(null)
  const opener = useRef<HTMLButtonElement>(null)
  // Only the newest answer may land: switching a filter twice quickly must not end on the first one's rows.
  const seq = useRef(0)

  // Typing settles for a moment before it is a query — one request per pause, not per letter.
  useEffect(() => {
    const t = window.setTimeout(() => setQ(search.trim()), 300)
    return () => window.clearTimeout(t)
  }, [search])

  const filterKey = [status, from, to, q, structureId, locationId, pay].join('|')
  const params = useMemo<HourlyLeaveListParams>(() => ({
    status, from: from || undefined, to: to || undefined, locationId: locationId || undefined,
    structureId: structureId || undefined, paid: pay === '' ? undefined : pay === 'paid', q: q || undefined,
  }), [status, from, to, q, structureId, locationId, pay])

  const load = useCallback(async () => {
    const mine = ++seq.current
    setFailure(null)
    setMoreFailed(false)
    setLoading(true)
    try {
      const r = await getHourlyLeaves(params)
      if (mine !== seq.current) return
      if (r.status === 200 && Array.isArray(r.data)) {
        setRows(r.data)
        setHasMore(r.data.length >= HOURLY_LEAVE_PAGE)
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
    } finally {
      if (mine === seq.current) setLoading(false)
    }
  }, [params])

  // The next page after the rows shown, under the same filters. A filter changed meanwhile wins: its answer is newer.
  async function loadMore() {
    if (moreSending.current || !rows) return
    moreSending.current = true
    const mine = seq.current
    setMoreBusy(true)
    setMoreFailed(false)
    try {
      const r = await getHourlyLeaves({ ...params, skip: rows.length })
      if (mine !== seq.current) return
      if (r.status === 200 && Array.isArray(r.data)) {
        const seen = new Set(rows.map((x) => x.id))
        const fresh = r.data.filter((x) => !seen.has(x.id))
        setRows([...rows, ...fresh])
        setHasMore(r.data.length >= HOURLY_LEAVE_PAGE)
        // Carry on reading where the new rows begin.
        if (fresh[0]) window.setTimeout(() => document.getElementById(`hl-more-${fresh[0]!.id}`)?.focus(), 0)
        return
      }
      setMoreFailed(true)
    } catch {
      if (mine === seq.current) setMoreFailed(true)
    } finally {
      moreSending.current = false
      setMoreBusy(false)
    }
  }

  const loadSummary = useCallback(async () => {
    try {
      const r = await getHourlyLeaveSummary()
      setSummary(r.status === 200 && r.data && !('error' in r.data) ? r.data : 'failed')
    } catch {
      setSummary('failed')
    }
  }, [])

  useEffect(() => { void load() }, [load])
  useEffect(() => { void loadSummary() }, [loadSummary])
  useEffect(() => {
    setOpened(null)
    if (keepCreated.current) keepCreated.current = false
    else setCreated(null)
  }, [filterKey])

  // Branches the caller may filter by (an admin all, a manager theirs). Structures are an administrator's list; a
  // company that has none is not shown a structure filter at all.
  useEffect(() => {
    getMyLocations().then(({ status: s, data }) => {
      if (s === 200 && Array.isArray(data)) setBranches(data.map((b) => ({ id: b.id, name: b.name })))
    }).catch(() => {})
  }, [])
  useEffect(() => {
    if (!isAdmin) return
    getStructures().then(({ status: s, data }) => {
      if (s === 200 && data && Array.isArray(data.structures)) {
        setStructures(data.structures.filter((x) => !x.archived)
          .map((x) => ({ id: x.id, name: x.name, locations: x.locations.map((l) => l.id) })))
      }
    }).catch(() => {})
  }, [isAdmin])

  // A toast says what happened and goes; an error stays until it is dealt with.
  useEffect(() => {
    if (!toast) return
    const t = window.setTimeout(() => setToast(null), 7000)
    return () => window.clearTimeout(t)
  }, [toast])

  const branchOptions = useMemo(() => {
    const inStructure = structures.find((x) => x.id === structureId)?.locations
    return inStructure ? branches.filter((b) => inStructure.includes(b.id)) : branches
  }, [branches, structures, structureId])

  // The new leave sits where the «Təsdiqlənib» list puts it. Only if that list does not reach it (past the pages
  // loaded, or the list failed) is it shown above the rows — still marked, so it is never out of sight.
  const shown = useMemo(() => {
    if (!created || rows?.some((r) => r.id === created.id) || loading) return rows
    return rows ? [created, ...rows] : [created]
  }, [rows, created, loading])

  // Once the new leave is on screen, focus and scroll go to it — the toast says what happened, the row shows it.
  useEffect(() => {
    if (!created || loading || focusedNew.current === created.id) return
    const more = document.getElementById(`hl-more-${created.id}`)
    if (!more) return
    focusedNew.current = created.id
    more.focus({ preventScroll: true })
    more.closest('tr')?.scrollIntoView?.({ block: 'center' })
  }, [created, loading, shown])

  if (switchedOff) {
    return (
      <div className="fb fb-info" role="status">
        <IconClock />
        <span>Saatlıq icazə şirkətiniz üçün aktiv deyil. Əvvəl yazılmış icazələr və hesabatlar dəyişmir.</span>
      </div>
    )
  }

  const filtered = status !== 'Pending' || from !== '' || to !== '' || search !== '' || structureId !== ''
    || locationId !== '' || pay !== ''
  const extraOn = [structureId, locationId, from, to, pay].filter((v) => v !== '').length

  function clearFilters() {
    setStatus('Pending')
    setFrom('')
    setTo('')
    setSearch('')
    setQ('')
    setStructureId('')
    setLocationId('')
    setPay('')
  }

  function decided(kind: Kind, l: HourlyLeave, paid: boolean) {
    setDeciding(null)
    setNotice(null)
    const when = `${l.employeeName}, ${dateLabel(l.date)} ${l.from}–${l.to}`
    setToast(kind === 'approve'
      ? {
          title: 'Təsdiqləndi.',
          detail: `${when} · ${paid ? 'ödənişli' : `ödənişsiz — işləmədiyi saatlar maaşdan çıxılacaq, ən çoxu ${durationLabel(l.minutes)}`}.`,
        }
      : kind === 'reject'
        ? { title: 'Rədd edildi.', detail: `${when}. Səbəbi işçi tətbiqdə görəcək.` }
        : { title: 'İcazə ləğv edildi — həmin saatlar yenidən iş vaxtı sayılır.', detail: `${when}.` })
    if (created?.id === l.id) setCreated(null)
    void load()
    void loadSummary()
  }

  function backToRow(id: string) {
    window.setTimeout(() => document.getElementById(`hl-more-${id}`)?.focus(), 0)
  }

  // What the filter found so far; a just-written row shown above it is not part of that count.
  const count = rows?.length ?? 0

  return (
    <div className="hl-page">
      <div className="att-head" style={{ marginBottom: 12 }}>
        <div>
          <h1 className="att-title">Saatlıq icazələr</h1>
          <div className="att-sub">
            {isManager ? 'Öz filiallarınızın işçiləri — müraciətlər və qərarlar' : 'Müraciətlər, qərarlar və rəhbərin yazdığı icazələr'}
          </div>
          <details className="hl-help">
            <summary>Hesabata necə təsir edir? <IconChevronDown aria-hidden="true" /></summary>
            <ul>
              <li>Təsdiqlənmiş icazə həmin saatları üzrlü edir — işçi yerində olmasa da gün pozulmuş sayılmır.</li>
              <li>Hesabatda faktiki işlənmiş saatlar və icazə saatları ayrıca görünür.</li>
              <li>Ödənişli icazənin saatları ödənişə hesablanır. Ödənişsizdə yalnız işçinin işləmədiyi saatlar maaşdan çıxılır — günün öz iş saatına nisbətdə.</li>
              <li>İşçi icazə vaxtı işləyibsə, işlədiyi saatlar silinmir və ikiqat sayılmır.</li>
            </ul>
          </details>
        </div>
        {mayManage && (
          <div className="att-head-act">
            <button
              ref={opener} type="button" className="btn btn-primary" aria-haspopup="dialog"
              onClick={() => { setNotice(null); setDrawer(true) }}
            >
              + İcazə yaz
            </button>
          </div>
        )}
      </div>

      <Stats summary={summary} isManager={isManager} />

      {notice && (
        <div className="fb fb-err" role="alert" style={{ marginBottom: 12 }}>
          <IconX />
          <span>{notice}</span>
        </div>
      )}

      <div className="att-filters" role="search" aria-label="İcazələri süz">
        <div className="att-f-row">
          <div className="att-f hl-search">
            <label className="att-f-lbl" htmlFor="hl-q">Axtarış</label>
            <div className="att-search">
              <IconSearch aria-hidden="true" />
              <input
                id="hl-q" type="search" placeholder="Ad və ya soyad" value={search} autoComplete="off"
                onChange={(e) => setSearch(e.target.value)}
              />
              {search && (
                <button type="button" className="att-clear" aria-label="Axtarışı təmizlə" onClick={() => { setSearch(''); setQ('') }}>
                  <IconX />
                </button>
              )}
            </div>
          </div>
          <button
            type="button" className="btn btn-ghost btn-sm hl-ftoggle" aria-expanded={moreFilters} aria-controls="hl-extra"
            onClick={() => setMoreFilters((v) => !v)}
          >
            Əlavə filtrlər{extraOn > 0 ? ` (${extraOn})` : ''} <IconChevronDown aria-hidden="true" />
          </button>
          {/* On a desktop these sit in the row; on a phone they fold behind «Əlavə filtrlər», so the list is not six
              fields further down the screen. */}
          <div id="hl-extra" className="hl-extra" data-open={moreFilters}>
          {isAdmin && structures.length > 0 && (
            <div className="att-f">
              <label className="att-f-lbl" htmlFor="hl-structure">Struktur</label>
              <select
                id="hl-structure" className="hl-sel" value={structureId}
                onChange={(e) => {
                  const next = e.target.value
                  setStructureId(next)
                  const inside = structures.find((x) => x.id === next)?.locations
                  if (inside && locationId && !inside.includes(locationId)) setLocationId('')
                }}
              >
                <option value="">Bütün strukturlar</option>
                {structures.map((x) => <option key={x.id} value={x.id}>{x.name}</option>)}
              </select>
            </div>
          )}
          {branches.length > 1 && (
            <div className="att-f">
              <label className="att-f-lbl" htmlFor="hl-branch">Filial</label>
              <select id="hl-branch" className="hl-sel" value={locationId} onChange={(e) => setLocationId(e.target.value)}>
                <option value="">Bütün filiallar</option>
                {branchOptions.map((b) => <option key={b.id} value={b.id}>{b.name}</option>)}
              </select>
            </div>
          )}
          <div className="att-f">
            <label className="att-f-lbl" htmlFor="hl-from">Tarixdən</label>
            <input id="hl-from" className="att-date-inp" type="date" value={from} max={to || undefined} onChange={(e) => setFrom(e.target.value)} />
          </div>
          <div className="att-f">
            <label className="att-f-lbl" htmlFor="hl-to">Tarixədək</label>
            <input id="hl-to" className="att-date-inp" type="date" value={to} min={from || undefined} onChange={(e) => setTo(e.target.value)} />
          </div>
          <div className="att-f">
            <label className="att-f-lbl" htmlFor="hl-pay">Ödəniş</label>
            <select id="hl-pay" className="hl-sel" value={pay} onChange={(e) => setPay(e.target.value as Pay)}>
              <option value="">Hamısı</option>
              <option value="paid">Ödənişli</option>
              <option value="unpaid">Ödənişsiz</option>
            </select>
          </div>
          </div>
        </div>
        <div className="att-f-foot">
          <div className="att-seg" role="group" aria-label="Status">
            {FILTERS.map((f) => (
              <button
                key={f.key} type="button" aria-pressed={status === f.key} className={status === f.key ? 'on' : undefined}
                onClick={() => { setDeciding(null); setStatus(f.key) }}
              >
                {f.label}
              </button>
            ))}
          </div>
          <div className="att-f-state">
            <span className="hl-count" aria-live="polite">
              {loading ? 'Yüklənir…' : rows ? `${count}${hasMore ? '+' : ''} qeyd` : ''}
            </span>
            {filtered && <button type="button" className="att-reset" onClick={clearFilters}>Filtrləri təmizlə</button>}
          </div>
        </div>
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

      <div className="tbl-wrap hl-table" aria-busy={loading || undefined}>
        <table>
          <caption className="sr-only">Saatlıq icazələr</caption>
          <thead>
            <tr>
              <th scope="col">İşçi</th>
              <th scope="col">Tarix</th>
              <th scope="col">Vaxt</th>
              <th scope="col" className="hl-th-dur">Müddət</th>
              <th scope="col">Ödəniş</th>
              <th scope="col">Status</th>
              <th scope="col">Qərar verən</th>
              <th scope="col" style={{ textAlign: 'right' }}>Əməliyyat</th>
            </tr>
          </thead>
          <tbody>
            {shown === null && !failure && (
              <tr>
                <td colSpan={8} className="muted" style={{ textAlign: 'center', padding: 28 }}>Yüklənir…</td>
              </tr>
            )}
            {shown?.map((l) => (
              <Row
                key={l.id} leave={l} mayManage={mayManage} isNew={created?.id === l.id}
                open={opened === l.id}
                deciding={deciding?.id === l.id ? deciding.kind : null}
                onToggle={() => { setDeciding(null); setOpened((o) => (o === l.id ? null : l.id)) }}
                onDecide={(kind) => { setNotice(null); setOpened(null); setDeciding({ id: l.id, kind }) }}
                onClose={() => { setDeciding(null); backToRow(l.id) }}
                onDecided={(kind, paid) => decided(kind, l, paid)}
                onStale={(text) => { setDeciding(null); setNotice(text); void load(); void loadSummary() }}
              />
            ))}
            {shown !== null && shown.length === 0 && (
              <tr>
                <td colSpan={8} style={{ textAlign: 'center', padding: 28 }}>
                  <Empty status={status} filtered={filtered} pay={pay} onClear={clearFilters} />
                </td>
              </tr>
            )}
          </tbody>
        </table>
      </div>
      {rows && hasMore && !loading && (
        <div style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: '8px 12px', marginTop: 10 }}>
          <button type="button" className="btn btn-ghost btn-sm" onClick={() => void loadMore()} disabled={moreBusy}>
            {moreBusy ? 'Yüklənir…' : `Növbəti ${HOURLY_LEAVE_PAGE} qeydi göstər`}
          </button>
          <span className="muted" style={{ fontSize: 12 }}>
            {count} qeyd göstərilir, siyahının davamı var. Hamısına baxmaq üçün düyməni basın və ya axtarış, filial,
            tarix ilə daraldın.
          </span>
          {moreFailed && (
            <span className="field-err" role="alert" style={{ margin: 0 }}>
              <IconX /> Növbəti qeydlər yüklənmədi — yenidən cəhd edin.
            </span>
          )}
        </div>
      )}

      {drawer && (
        <HourlyLeaveDrawer
          isManager={isManager}
          me={me}
          onClose={() => { setDrawer(false); window.setTimeout(() => opener.current?.focus(), 0) }}
          onCreated={(l) => {
            // A desk entry is granted at once, so it belongs under «Təsdiqlənib», not «Gözləyir»: the list switches
            // there, with the other filters cleared so nothing hides it, and marks the new row.
            const switching = filterKey !== APPROVED_ONLY
            if (switching) keepCreated.current = true
            // Loading from this moment, not from the reload's first tick: until the «Təsdiqlənib» rows arrive, the new
            // leave is neither shown above the old «Gözləyir» rows nor given focus there.
            setLoading(true)
            setDrawer(false)
            setDeciding(null)
            setStatus('Approved')
            setFrom('')
            setTo('')
            setSearch('')
            setQ('')
            setStructureId('')
            setLocationId('')
            setPay('')
            setCreated(l)
            setToast({
              title: 'İcazə yazıldı və təsdiqləndi.',
              detail: `${l.employeeName}, ${dateLabel(l.date)} ${l.from}–${l.to} · ${l.isPaid ? 'ödənişli' : 'ödənişsiz'}. «Təsdiqlənib» siyahısında «Yeni» kimi vurğulanıb.`,
            })
            if (!switching) void load()
            void loadSummary()
          }}
        />
      )}

      {toast && (
        <div className="fb fb-ok hl-toast" role="status">
          <IconCheck />
          <span><b>{toast.title}</b>{toast.detail && <> {toast.detail}</>}</span>
          <button type="button" className="hl-toast-x" aria-label="Bağla" onClick={() => setToast(null)}>
            <IconX width={14} height={14} />
          </button>
        </div>
      )}
    </div>
  )
}

/** Three figures from the server, or none: a figure it could not give is not guessed. */
function Stats({ summary, isManager }: { summary: HourlyLeaveSummary | null | 'failed'; isManager: boolean }) {
  if (summary === 'failed') return null
  const s = summary
  const busy = s === null
  const hours = s ? (s.todayMinutes === 0 ? '0 saat' : durationLabel(s.todayMinutes)) : '—'
  return (
    <section className="hl-stats" aria-label="Göstəricilər">
      <div className="hl-stat" aria-busy={busy || undefined}>
        <div className="hl-stat-v">{s ? s.pending : '—'}</div>
        <div className="hl-stat-l">Gözləyən müraciət</div>
        <div className="hl-stat-s hl-stat-opt">{isManager ? 'sizin qərarınızı gözləyir' : 'qərar gözləyir'}</div>
      </div>
      <div className="hl-stat" aria-busy={busy || undefined}>
        <div className="hl-stat-v">{s ? s.approvedToday : '—'}</div>
        <div className="hl-stat-l">Bu gün təsdiqlənib</div>
        <div className="hl-stat-s hl-stat-opt">bu gün verilən qərarlar</div>
      </div>
      <div className="hl-stat" aria-busy={busy || undefined}>
        <div className="hl-stat-v">{hours}</div>
        <div className="hl-stat-l">Bu günün icazə saatları</div>
        <div className="hl-stat-s">{s ? `${s.todayCount} icazə · ${dateLabel(s.date)}` : ' '}</div>
      </div>
    </section>
  )
}

function Empty({ status, filtered, pay, onClear }: { status: Filter; filtered: boolean; pay: Pay; onClear: () => void }) {
  const payOnly = pay !== '' && (status === 'Pending' || status === 'Rejected')
  return (
    <div className="muted">
      {payOnly
        ? 'Ödəniş növü yalnız təsdiqlənmiş icazələrdə olur — statusu «Təsdiqlənib» və ya «Hamısı» seçin.'
        : status === 'Pending' && !filtered
          ? 'Gözləyən müraciət yoxdur.'
          : 'Bu seçimə uyğun icazə yoxdur.'}
      {filtered && (
        <div style={{ marginTop: 8 }}>
          <button type="button" className="btn btn-ghost btn-sm" onClick={onClear}>Filtrləri təmizlə</button>
        </div>
      )}
    </div>
  )
}

function payText(l: HourlyLeave) {
  if (l.status === 'Approved' || l.status === 'Revoked') {
    const text = l.isPaid ? 'Ödənişli' : 'Ödənişsiz'
    if (l.status === 'Revoked') return <span className="muted">{text}</span>
    return l.isPaid ? <span>{text}</span> : <span className="hl-pay-unpaid">{text}</span>
  }
  if (l.status === 'Pending') return <span className="muted">Qərarda seçilir</span>
  return <span className="muted">—</span>
}

function effectText(l: HourlyLeave): string {
  switch (l.status) {
    case 'Approved':
      return l.isPaid ? 'Saatlar üzrlüdür və ödənişə hesablanır.' : `Saatlar üzrlüdür. ${unpaidPayNote(l.minutes)}`
    case 'Pending':
      return 'Hələ hesabata düşmür — qərar verildikdən sonra düşəcək.'
    case 'Revoked':
      return 'Ləğv edilib — həmin saatlar yenidən iş vaxtı sayılır.'
    default:
      return 'Hesabata düşmür.'
  }
}

function Row({ leave: l, mayManage, isNew, open, deciding, onToggle, onDecide, onClose, onDecided, onStale }: {
  leave: HourlyLeave
  mayManage: boolean
  isNew: boolean
  open: boolean
  deciding: Kind | null
  onToggle: () => void
  onDecide: (kind: Kind) => void
  onClose: () => void
  onDecided: (kind: Kind, paid: boolean) => void
  onStale: (text: string) => void
}) {
  const detailId = `hl-detail-${l.id}`
  return (
    <>
      <tr className={`hl-row${isNew ? ' hl-new' : ''}`}>
        <td className="hl-td-who" style={{ fontWeight: 700, color: 'var(--c900)' }}>
          <div>
            <EmployeeLink id={l.employeeId} name={l.employeeName} />
            {isNew && <span className="hl-new-tag">Yeni</span>}
            {l.locationName && <div className="muted" style={{ fontSize: 12, fontWeight: 500 }}>{l.locationName}</div>}
          </div>
        </td>
        <td className="hl-td-date"><span className="mono">{dateLabel(l.date)}</span></td>
        <td className="hl-td-time">
          <span className="mono" style={{ whiteSpace: 'nowrap' }}>{l.from}–{l.to}</span>
          {/* Shown only between 1201 and 1440px, where the duration column gives its width to the actions. */}
          <div className="hl-dur-sub">{durationLabel(l.minutes)}</div>
        </td>
        <td className="hl-td-dur" style={{ whiteSpace: 'nowrap' }}>{durationLabel(l.minutes)}</td>
        <td className="hl-td-pay" style={{ whiteSpace: 'nowrap' }}>{payText(l)}</td>
        <td className="hl-td-status"><span className={`badge ${BADGE[l.status]}`}>{STATUS_LABEL[l.status]}</span></td>
        <td className="hl-td-dec">
          {l.decidedByName
            ? <div><div>{l.decidedByName}</div>{l.decidedAtUtc && <div className="hl-when">{fmtDateTime(l.decidedAtUtc)}</div>}</div>
            : <span className="muted">—</span>}
        </td>
        {/* The same facts in one cell, for the narrow layout (theme.css, .hl-table) where the columns above are hidden. */}
        <td className="hl-td-when">
          <div><span className="mono">{dateLabel(l.date)} · {l.from}–{l.to}</span> · {durationLabel(l.minutes)}</div>
          <div className="hl-when-sub">
            {payText(l)}
            {l.decidedByName && <span> · Qərar: {l.decidedByName}{l.decidedAtUtc ? `, ${fmtDateTime(l.decidedAtUtc)}` : ''}</span>}
          </div>
        </td>
        <td className="hl-td-act">
          <div className="hl-acts">
            {l.own ? (
              <span className="muted" style={{ fontSize: 12 }}>Sizin müraciətiniz — başqası qərar verir</span>
            ) : mayManage && deciding === null && (
              <>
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
              </>
            )}
            <button
              type="button" id={`hl-more-${l.id}`} className="btn btn-ghost btn-sm hl-more" title="Ətraflı"
              aria-expanded={open} aria-controls={open ? detailId : undefined} onClick={onToggle}
            >
              <span className="hl-more-t">Ətraflı</span> <IconChevronDown aria-hidden="true" />
            </button>
          </div>
        </td>
      </tr>
      {open && (
        <tr className="hl-detail" id={detailId}>
          <td colSpan={8}>
            <dl className="hl-dl">
              <dt>Səbəb</dt>
              <dd>{l.reason}</dd>
              <dt>Müraciət</dt>
              <dd>
                {l.requestedByName ? `${l.requestedByName} yazıb` : 'İşçinin özü'}
                <span className="hl-when"> · {fmtDateTime(l.createdAtUtc)}</span>
              </dd>
              <dt>Qərar</dt>
              <dd>
                {l.decidedByName
                  ? <>{l.decidedByName}{l.decidedAtUtc && <span className="hl-when"> · {fmtDateTime(l.decidedAtUtc)}</span>}</>
                  : l.status === 'Pending' ? 'Gözləyir' : l.status === 'Cancelled' ? 'İşçi müraciəti geri götürüb' : '—'}
              </dd>
              {l.decisionNote && (<><dt>Qərar qeydi</dt><dd>«{l.decisionNote}»</dd></>)}
              <dt>Hesabata təsiri</dt>
              <dd>{effectText(l)}</dd>
            </dl>
          </td>
        </tr>
      )}
      {deciding && (
        <tr className="hl-detail">
          <td colSpan={8}>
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
  onDecided: (kind: Kind, paid: boolean) => void
  onStale: (text: string) => void
}) {
  const [paid, setPaid] = useState(leave.isPaid)
  const [note, setNote] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const sending = useRef(false)
  const form = useRef<HTMLFormElement>(null)
  const noteId = useId()
  const errId = useId()
  const noteRequired = kind !== 'approve'

  // Focus moves into the panel that opened, so a keyboard user is where the decision is.
  useEffect(() => {
    form.current?.querySelector<HTMLElement>(kind === 'approve' ? '.seg-btn[aria-pressed="true"]' : 'textarea')?.focus()
  }, [kind])

  async function submit(e: React.FormEvent) {
    e.preventDefault()
    if (sending.current) return
    const clean = note.trim()
    if (noteRequired && clean.length < 3) {
      setError(kind === 'reject' ? 'Rədd etmə səbəbini yazın — işçi onu görəcək.' : 'Ləğv etmə səbəbini yazın — işçi onu görəcək.')
      return
    }
    sending.current = true
    setBusy(true)
    setError(null)
    try {
      const r = kind === 'approve'
        ? await approveHourlyLeave(leave.id, paid, clean || undefined)
        : kind === 'reject'
          ? await rejectHourlyLeave(leave.id, clean)
          : await revokeHourlyLeave(leave.id, clean)
      if (r.status === 200 && r.data && !('error' in r.data)) {
        onDecided(kind, paid)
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
      sending.current = false
      setBusy(false)
    }
  }

  const title = kind === 'approve' ? 'Təsdiq' : kind === 'reject' ? 'Rədd etmə' : 'Təsdiqlənmiş icazəni ləğv etmə'

  return (
    <form
      ref={form} onSubmit={submit} style={{ display: 'grid', gap: 10, maxWidth: 560, padding: '4px 0' }} noValidate
      onKeyDown={(e) => { if (e.key === 'Escape' && !busy) { e.preventDefault(); onClose() } }}
    >
      <div style={{ fontWeight: 700, color: 'var(--c900)' }}>
        {title}: {leave.employeeName}, {dateLabel(leave.date)} {leave.from}–{leave.to}
      </div>
      <p style={{ fontSize: 13, margin: 0, color: 'var(--c600)', overflowWrap: 'anywhere' }}>
        <span className="muted">Səbəb:</span> {leave.reason}
      </p>
      {kind === 'approve' && (
        <div>
          <span className="form-label" id={`${noteId}-pay`}>Ödəniş</span>
          <div className="seg" role="group" aria-labelledby={`${noteId}-pay`} style={{ maxWidth: 360 }}>
            <button type="button" className="seg-btn" aria-pressed={paid} onClick={() => setPaid(true)}>Ödənişli</button>
            <button type="button" className="seg-btn" aria-pressed={!paid} onClick={() => setPaid(false)}>Ödənişsiz</button>
          </div>
          <p className={`hl-pay-note${paid ? '' : ' unpaid'}`}>
            {paid
              ? 'İcazə saatları ödənişə hesablanır.'
              : unpaidPayNote(leave.minutes)}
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
