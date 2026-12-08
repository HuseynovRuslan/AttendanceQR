import { useEffect, useMemo, useRef, useState, type KeyboardEvent as ReactKeyboardEvent } from 'react'
import './operator.css'
import { Link, NavLink, Outlet, useLocation, useNavigate } from 'react-router-dom'
import { useAuth } from '../../auth/AuthContext'
import { getSuperDashboard, getSuperMe, getSuperTenants, searchSuperUsers, type SuperDashboard, type SuperTenant, type SuperUser } from '../../api/admin'
import { noteOperatorSessionEnded } from '../../api/client'
import { matchesSearch } from '../../lib/searchFold'
import { OperatorContext } from './OperatorContext'
import { Icon, MaskIcon, bakuToday, fmtLongDay, useDismiss } from './ui'
import type { IconName } from './assets'
import { TENANTS_CHANGED } from './tenants/shared'

type NavItem = { to: string; label: string; icon: IconName; end: boolean; perm?: string }

// The console's own navigation — nothing here is a single company's screen; every item looks ACROSS tenants.
// A `perm` hides the item unless the operator's role holds that power (the server enforces it regardless).
const MANAGE: NavItem[] = [
  { to: '/', label: 'İcmal', icon: 'navGrid', end: true },
  { to: '/tenants', label: 'Şirkətlər', icon: 'navBuilding', end: false },
  // The CUSTOMER's question, and the only place in the product that can answer it: which people one legal
  // entity employs, wherever they stand. Ungated so «Qrup rəhbəri» keeps it; the server still checks.
  { to: '/paper-roster', label: 'Sənəd üzrə siyahı', icon: 'navUsers', end: false },
  { to: '/health', label: 'Sağlamlıq', icon: 'navClock', end: false },
  // Business sections — hidden from «Qrup rəhbəri», who is the customer's group head and has no business
  // seeing our plans, prices, invoices or the operator trail.
  { to: '/billing', label: 'Ödənişlər', icon: 'navCard', end: false, perm: 'ViewBusiness' },
  { to: '/announcements', label: 'Qlobal elan', icon: 'navBell', end: false, perm: 'Announce' },
]
const PLATFORM: NavItem[] = [
  { to: '/users', label: 'İstifadəçilər', icon: 'navUsers', end: false },
  { to: '/team', label: 'Komanda', icon: 'navCheck', end: false, perm: 'ManageTeam' },
  { to: '/audit', label: 'Audit', icon: 'navChart', end: false, perm: 'ViewBusiness' },
]

/** Screens built before the redesign carry no heading of their own — the shell gives them the design's. */
const PAGE_HEADS: Record<string, { title: string; sub: string }> = {
  '/health': { title: 'Sağlamlıq', sub: 'Şirkətlərin istifadə aktivliyi və skan siqnalları.' },
  '/billing': { title: 'Ödənişlər', sub: 'Aylıq hesablar, ödənişlər və borclar.' },
  '/announcements': { title: 'Qlobal elan', sub: 'Bütün şirkətlərin işçilərinə platforma elanı göndərin.' },
  '/users': { title: 'İstifadəçilər', sub: 'Platformadakı istənilən istifadəçini tapın və girişinə kömək edin.' },
  '/team': { title: 'Komanda', sub: 'Operator komandası və onların rolları.' },
  '/audit': { title: 'Audit', sub: 'Operatorların platformada etdiyi bütün əməliyyatların izi.' },
}

const ROLE_LABEL: Record<string, string> = { Full: 'Tam səlahiyyət', Support: 'Dəstək', Billing: 'Faktura', GroupHead: 'Qrup rəhbəri' }
const ROLE_TITLE: Record<string, string> = { Full: 'Super Admin', Support: 'Dəstək operatoru', Billing: 'Faktura operatoru', GroupHead: 'Qrup rəhbəri' }

/** QRLog's own public contact (landing/src/data/site.ts). */
const SUPPORT = { email: 'info@qrlog.az', phone: '+994 50 600 16 55' }

function crumbsFor(pathname: string): { group: string; page: string } {
  if (pathname === '/tenants/new') return { group: 'İdarəetmə', page: 'Şirkətlər / Yeni şirkət' }
  if (pathname.startsWith('/tenants/')) return { group: 'İdarəetmə', page: 'Şirkətlər / Şirkət detalları' }
  const all = [...MANAGE, ...PLATFORM]
  const item = all.find((n) => (n.end ? pathname === n.to : pathname.startsWith(n.to)))
  const group = PLATFORM.some((n) => n === item) ? 'Platforma' : 'İdarəetmə'
  return { group, page: item?.label ?? 'SuperAdmin paneli' }
}

const IS_MAC = typeof navigator !== 'undefined' && /Mac|iPhone|iPad/.test(navigator.platform || navigator.userAgent)

/**
 * The operator console's frame (admin.qrlog.az) — «QRlog • Premium admin paneli» from the Figma redesign: a
 * navy sidebar, a top bar with the breadcrumb, a platform-wide search, the attention bell and the account,
 * and the page underneath. Rendered only for an authenticated operator who is NOT impersonating.
 */
export function OperatorLayout() {
  const { email, logout } = useAuth()
  const location = useLocation()
  const navigate = useNavigate()
  const [sideOpen, setSideOpen] = useState(false)
  const [operator, setOperator] = useState<{ role: string | null; permissions: string[] }>({ role: null, permissions: [] })
  const [tenants, setTenants] = useState<SuperTenant[] | null>(null)
  const [tenantCount, setTenantCount] = useState<number | null>(null)
  const [dashboard, setDashboard] = useState<SuperDashboard | null>(null)

  useEffect(() => {
    void getSuperMe().then((r) => {
      // Not an operator session (SEC-005): a token from before the console had sessions of its own, or one from an
      // ordinary sign-in. Every panel would only be refused, so sign it out — the operator login is the way back in.
      if (r.status === 200 && r.data && !r.data.isSuperAdmin) {
        noteOperatorSessionEnded()
        logout()
        return
      }
      if (r.status === 200 && r.data) setOperator({ role: r.data.role, permissions: r.data.permissions ?? [] })
    })
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  // The companies feed the sidebar count and the search; refetched whenever a page says they changed.
  useEffect(() => {
    let alive = true
    async function fetchTenants() {
      const { status, data } = await getSuperTenants()
      if (!alive) return
      if (status === 200 && Array.isArray(data)) {
        setTenants(data)
        setTenantCount(data.length)
      }
    }
    void fetchTenants()
    function onChanged(e: Event) {
      const list = (e as CustomEvent<SuperTenant[] | undefined>).detail
      if (Array.isArray(list)) {
        setTenants(list)
        setTenantCount(list.length)
      } else {
        void fetchTenants()
      }
      // The bell reads the same companies — a switched-off one belongs in it, a scanned one no longer does.
      void loadDashboard()
    }
    window.addEventListener(TENANTS_CHANGED, onChanged)
    return () => { alive = false; window.removeEventListener(TENANTS_CHANGED, onChanged) }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  async function loadDashboard() {
    const { status, data } = await getSuperDashboard()
    if (status === 200 && data && !('error' in data)) setDashboard(data as SuperDashboard)
  }
  useEffect(() => { void loadDashboard() }, [])

  useEffect(() => setSideOpen(false), [location.pathname])

  // The part before the @ — a name, not an address; the whole address stays in the tooltip.
  const displayName = useMemo(() => (email ? email.split('@')[0] : '—'), [email])
  const roleLabel = operator.role ? ROLE_LABEL[operator.role] ?? operator.role : 'Operator'
  const roleTitle = operator.role ? ROLE_TITLE[operator.role] ?? 'Operator' : 'Super Admin'
  const can = (perm?: string) => !perm || operator.permissions.includes(perm)
  const crumbs = crumbsFor(location.pathname)
  const head = PAGE_HEADS[location.pathname]

  return (
    <div className="opx">
      {sideOpen && <div className="opx-scrim" onClick={() => setSideOpen(false)} />}

      <aside className={`opx-side${sideOpen ? ' open' : ''}`} aria-label="Əsas naviqasiya">
        <Link to="/" className="opx-logo" aria-label="QRlog — İcmal">
          <div className="opx-logo-word"><span>QR</span><span>log</span></div>
          <div className="opx-logo-sub">PLATFORMA İDARƏETMƏSİ</div>
        </Link>
        <div className="opx-side-rule" />

        <AccountMenu
          anchor="side"
          name={displayName}
          email={email}
          role={roleLabel}
          canTeam={can('ManageTeam')}
          onLogout={logout}
        />

        <div className="opx-nav-label">İDARƏETMƏ</div>
        <nav className="opx-nav" aria-label="İdarəetmə">
          {MANAGE.filter((n) => can(n.perm)).map((n) => (
            <NavLink key={n.to} to={n.to} end={n.end} className={({ isActive }) => `opx-nav-item${isActive ? ' active' : ''}`}>
              <MaskIcon name={n.icon} />
              {n.label}
              {n.to === '/tenants' && tenantCount != null && <span className="opx-nav-count">{tenantCount}</span>}
            </NavLink>
          ))}
        </nav>

        <div className="opx-nav-label second">PLATFORMA</div>
        <nav className="opx-nav" aria-label="Platforma">
          {PLATFORM.filter((n) => can(n.perm)).map((n) => (
            <NavLink key={n.to} to={n.to} end={n.end} className={({ isActive }) => `opx-nav-item${isActive ? ' active' : ''}`}>
              <MaskIcon name={n.icon} />
              {n.label}
            </NavLink>
          ))}
        </nav>

        <div className="opx-side-rule" style={{ margin: '26px 24px 0' }} />
        <SupportCard />

        <div className="opx-side-foot">
          <div className="opx-side-rule" />
          <button type="button" className="opx-logout" onClick={logout}>
            <MaskIcon name="navLogout" />
            Çıxış
          </button>
          <div className="opx-copy">QRlog © {new Date().getFullYear()}</div>
        </div>
      </aside>

      <div className="opx-main">
        <header className="opx-top">
          <button type="button" className="opx-burger" aria-label={sideOpen ? 'Menyunu bağla' : 'Menyunu aç'} onClick={() => setSideOpen((v) => !v)}>
            <svg width="20" height="20" viewBox="0 0 20 20" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" aria-hidden="true">
              <path d="M3 5h14M3 10h14M3 15h14" />
            </svg>
          </button>
          <nav className="opx-crumbs" aria-label="Breadcrumb">
            <Link to="/">{crumbs.group}</Link>
            <Icon name="topBreadcrumbChevron" />
            <b aria-current="page">{crumbs.page}</b>
          </nav>

          <div className="opx-top-end">
            <GlobalSearch tenants={tenants} navigate={navigate} can={can} />
            <Bell dashboard={dashboard} onOpen={() => void loadDashboard()} />
            <span className="opx-top-rule" aria-hidden="true" />
            <AccountMenu
              anchor="top"
              name={displayName}
              email={email}
              role={roleLabel}
              title={roleTitle}
              canTeam={can('ManageTeam')}
              onLogout={logout}
            />
          </div>
        </header>

        <main className="opx-content">
          <OperatorContext.Provider value={operator}>
            {head && (
              <div className="opx-head">
                <div className="opx-head-t">
                  <h1 className="opx-title">{head.title}</h1>
                  <p className="opx-sub">{head.sub}</p>
                </div>
              </div>
            )}
            <Outlet />
          </OperatorContext.Provider>
        </main>

        <footer className="opx-foot">
          <span>QRlog · SuperAdmin paneli</span>
          <span>Məlumat tarixi: {fmtLongDay(bakuToday())}</span>
        </footer>
      </div>
    </div>
  )
}

// ── Account («İş sahəsi» card in the sidebar, the name in the top bar) ───────────────────────────

function AccountMenu({ anchor, name, email, role, title, canTeam, onLogout }: {
  anchor: 'side' | 'top'
  name: string
  email: string | null
  role: string
  title?: string
  canTeam: boolean
  onLogout: () => void
}) {
  const [open, setOpen] = useState(false)
  const wrap = useRef<HTMLDivElement>(null)
  useDismiss(open, () => setOpen(false), wrap)

  const panel = open && (
    <div
      className="opx-pop"
      role="menu"
      style={anchor === 'side' ? { top: 70, left: 16, right: 16, minWidth: 0 } : { top: 52, right: 0 }}
    >
      <div style={{ padding: '10px 12px 12px' }}>
        <div style={{ fontSize: 14, fontWeight: 600 }}>{name}</div>
        <div style={{ fontSize: 12, color: '#54647a', marginTop: 2, overflowWrap: 'anywhere' }}>{email ?? '—'}</div>
        <span className="opx-pill plain active" style={{ marginTop: 10, height: 24, fontSize: 12 }}>{role}</span>
      </div>
      <div className="opx-pop-sep" />
      {canTeam && <Link role="menuitem" className="opx-pop-item" to="/team" onClick={() => setOpen(false)}>Komanda və rollar</Link>}
      <Link role="menuitem" className="opx-pop-item" to="/audit" onClick={() => setOpen(false)}>Əməliyyat tarixçəsi</Link>
      <button type="button" role="menuitem" className="opx-pop-item" style={{ color: '#b6472d' }} onClick={onLogout}>Çıxış</button>
    </div>
  )

  if (anchor === 'side') {
    return (
      <div ref={wrap} style={{ position: 'relative' }}>
        <button type="button" className="opx-workspace" aria-haspopup="menu" aria-expanded={open} title={email ?? undefined} onClick={() => setOpen((v) => !v)}>
          <MaskIcon name="navShield" size={23} />
          <span className="opx-workspace-t"><b>{name}</b><span>{role}</span></span>
          <MaskIcon name="navChevronDown" size={16} />
        </button>
        {panel}
      </div>
    )
  }

  return (
    <div ref={wrap} style={{ position: 'relative' }}>
      <button type="button" className="opx-me" aria-haspopup="menu" aria-expanded={open} title={email ?? undefined} onClick={() => setOpen((v) => !v)}>
        <Icon name="topShield" />
        <span className="opx-me-t"><b>{title}</b><span>{name}</span></span>
        <Icon name="chevronDown" />
      </button>
      {panel}
    </div>
  )
}

// ── «Dəstək mərkəzi» ─────────────────────────────────────────────────────────────────────────────

function SupportCard() {
  const [open, setOpen] = useState(false)
  const wrap = useRef<HTMLDivElement>(null)
  useDismiss(open, () => setOpen(false), wrap)
  const digits = SUPPORT.phone.replace(/\D/g, '')

  return (
    <div ref={wrap} style={{ position: 'relative' }}>
      <button type="button" className="opx-help" aria-haspopup="menu" aria-expanded={open} onClick={() => setOpen((v) => !v)}>
        <span className="opx-help-t"><MaskIcon name="navHelp" />Dəstək mərkəzi</span>
        <span className="opx-help-s">Sizə necə kömək edək?<MaskIcon name="navChevronRight" size={16} /></span>
      </button>
      {open && (
        <div className="opx-pop" role="menu" style={{ bottom: 96, left: 16, right: 16, minWidth: 0 }}>
          <div className="opx-pop-h">QRLog DƏSTƏK XƏTTİ</div>
          <a role="menuitem" className="opx-pop-item" href={`https://wa.me/${digits}`} target="_blank" rel="noreferrer">
            <span>WhatsApp<small>{SUPPORT.phone}</small></span>
          </a>
          <a role="menuitem" className="opx-pop-item" href={`tel:+${digits}`}>
            <span>Zəng et<small>{SUPPORT.phone}</small></span>
          </a>
          <a role="menuitem" className="opx-pop-item" href={`mailto:${SUPPORT.email}`}>
            <span>E-poçt<small>{SUPPORT.email}</small></span>
          </a>
        </div>
      )}
    </div>
  )
}

// ── The attention bell ───────────────────────────────────────────────────────────────────────────

function Bell({ dashboard, onOpen }: { dashboard: SuperDashboard | null; onOpen: () => void }) {
  const [open, setOpen] = useState(false)
  const wrap = useRef<HTMLDivElement>(null)
  useDismiss(open, () => setOpen(false), wrap)
  const items = dashboard?.attention ?? []

  return (
    <div ref={wrap} style={{ position: 'relative' }}>
      <button
        type="button"
        className="opx-bell"
        aria-label={items.length > 0 ? `Bildirişlər: ${items.length} şirkət diqqət tələb edir` : 'Bildirişlər'}
        aria-haspopup="dialog"
        aria-expanded={open}
        onClick={() => { if (!open) onOpen(); setOpen((v) => !v) }}
      >
        <Icon name="topBell" />
        {items.length > 0 && <span className="opx-bell-dot" />}
      </button>
      {open && (
        <div className="opx-pop" role="dialog" aria-label="Diqqət tələb edir" style={{ top: 40, right: -60, width: 360 }}>
          <div className="opx-pop-h">DİQQƏT TƏLƏB EDİR</div>
          {items.length === 0 ? (
            <div className="opx-pop-empty">Hər şey qaydasındadır — diqqət tələb edən şirkət yoxdur.</div>
          ) : (
            items.map((a) => (
              <Link key={a.id} className="opx-pop-item" to={`/tenants/${a.id}`} onClick={() => setOpen(false)}>
                <span style={{ minWidth: 0, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>{a.displayName}</span>
                <span className="opx-pop-tag" style={{ marginLeft: 'auto' }}>{a.reason}</span>
              </Link>
            ))
          )}
        </div>
      )}
    </div>
  )
}

// ── «Platformada axtar…» (⌘K / Ctrl K) ─────────────────────────────────────────────────────────

type Hit = { key: string; label: string; sub?: string; end?: string; go: string }

function GlobalSearch({ tenants, navigate, can }: {
  tenants: SuperTenant[] | null
  navigate: (to: string) => void
  can: (perm?: string) => boolean
}) {
  const [q, setQ] = useState('')
  const [open, setOpen] = useState(false)
  const [users, setUsers] = useState<SuperUser[]>([])
  const [active, setActive] = useState(0)
  const input = useRef<HTMLInputElement>(null)
  const wrap = useRef<HTMLDivElement>(null)
  useDismiss(open, () => setOpen(false), wrap)

  useEffect(() => {
    function onKey(e: KeyboardEvent) {
      if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === 'k') {
        e.preventDefault()
        input.current?.focus()
        setOpen(true)
      }
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [])

  // People are searched on the server (across every company); companies and sections are already here.
  useEffect(() => {
    const term = q.trim()
    if (term.length < 2) { setUsers([]); return }
    let cancelled = false
    const h = setTimeout(() => {
      void searchSuperUsers(term).then(({ status, data }) => {
        if (!cancelled && status === 200 && Array.isArray(data)) setUsers(data.slice(0, 6))
      })
    }, 250)
    return () => { cancelled = true; clearTimeout(h) }
  }, [q])

  const groups = useMemo(() => {
    const term = q.trim()
    const sections: Hit[] = [...MANAGE, ...PLATFORM]
      .filter((n) => can(n.perm) && term && matchesSearch(term, n.label))
      .map((n) => ({ key: `s-${n.to}`, label: n.label, sub: 'Bölmə', go: n.to }))
    const companies: Hit[] = (tenants ?? [])
      .filter((t) => term && matchesSearch(term, t.displayName, t.slug, t.taxId, t.contactName, t.contactEmail))
      .slice(0, 6)
      .map((t) => ({ key: `t-${t.id}`, label: t.displayName, sub: `${t.employeeCount} işçi · ${t.locationCount} filial`, end: t.isActive ? 'Aktiv' : 'Passiv', go: `/tenants/${t.id}` }))
    const people: Hit[] = users.map((u) => ({
      key: `u-${u.id}`, label: u.fullName, sub: u.tenantName ?? u.tenantSlug ?? '', end: u.role, go: `/users?q=${encodeURIComponent(u.fullName)}`,
    }))
    return [
      { title: 'ŞİRKƏTLƏR', hits: companies },
      { title: 'İSTİFADƏÇİLƏR', hits: people },
      { title: 'BÖLMƏLƏR', hits: sections },
    ].filter((g) => g.hits.length > 0)
  }, [q, tenants, users, can])

  const flat = groups.flatMap((g) => g.hits)
  useEffect(() => setActive(0), [q])

  function go(hit: Hit) {
    setOpen(false)
    setQ('')
    input.current?.blur()
    navigate(hit.go)
  }

  function onKeyDown(e: ReactKeyboardEvent<HTMLInputElement>) {
    if (e.key === 'ArrowDown') { e.preventDefault(); setActive((i) => Math.min(flat.length - 1, i + 1)) }
    else if (e.key === 'ArrowUp') { e.preventDefault(); setActive((i) => Math.max(0, i - 1)) }
    else if (e.key === 'Enter' && flat[active]) { e.preventDefault(); go(flat[active]) }
    else if (e.key === 'Escape') { setOpen(false); input.current?.blur() }
  }

  let index = -1
  return (
    <div ref={wrap} className="opx-search">
      <label className="opx-search-box">
        <Icon name="topSearch" />
        <input
          ref={input}
          value={q}
          placeholder="Platformada axtar..."
          aria-label="Platformada axtar"
          role="combobox"
          aria-expanded={open && q.trim().length > 0}
          aria-controls="opx-search-results"
          aria-autocomplete="list"
          onChange={(e) => { setQ(e.target.value); setOpen(true) }}
          onFocus={() => setOpen(true)}
          onKeyDown={onKeyDown}
        />
        <span className="opx-kbd" aria-hidden="true">{IS_MAC ? '⌘ K' : 'Ctrl K'}</span>
      </label>
      {open && q.trim().length > 0 && (
        <div id="opx-search-results" className="opx-pop" role="listbox" style={{ top: 48, left: 0, right: 0, maxHeight: 420, overflowY: 'auto' }}>
          {flat.length === 0 ? (
            <div className="opx-pop-empty">{q.trim().length < 2 ? 'Axtarmaq üçün ən azı 2 hərf yazın.' : 'Heç nə tapılmadı.'}</div>
          ) : groups.map((g) => (
            <div key={g.title}>
              <div className="opx-pop-h">{g.title}</div>
              {g.hits.map((h) => {
                index++
                const i = index
                return (
                  <button
                    key={h.key}
                    type="button"
                    role="option"
                    aria-selected={i === active}
                    className={`opx-pop-item${i === active ? ' is-on' : ''}`}
                    onMouseEnter={() => setActive(i)}
                    onClick={() => go(h)}
                  >
                    <span style={{ minWidth: 0 }}>
                      <span style={{ display: 'block', overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>{h.label}</span>
                      {h.sub && <small>{h.sub}</small>}
                    </span>
                    {h.end && <span className="opx-pop-end">{h.end}</span>}
                  </button>
                )
              })}
            </div>
          ))}
        </div>
      )}
    </div>
  )
}
