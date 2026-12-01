import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router-dom'
import {
  bulkSetTenantActive,
  downloadTenantsExport,
  getIndustries,
  getSuperTenants,
  type SuperTenant,
} from '../../../api/admin'
import { fmtDate, fmtDayMonth } from '../../../lib/format'
import { matchesSearch } from '../../../lib/searchFold'
import { ActionMenu, Check, Icon, SelectBox, StatusPill, bakuToday, daysBetween, fmtCount, useDismiss } from '../ui'
import { useTenantDialogs } from './TenantDialogs'
import { announceTenantsChanged, errorText } from './shared'

type Status = '' | 'active' | 'passive'
type ScanFilter = '' | 'today' | 'week' | 'stale' | 'never'
type AdminFilter = '' | 'assigned' | 'missing'
type SortKey = 'default' | 'name' | 'employees' | 'locations' | 'scan'
type Load = 'loading' | 'ready' | 'error' | 'stopped'

const SCAN_LABEL: Record<Exclude<ScanFilter, ''>, string> = {
  today: 'Bu gün',
  week: 'Son 7 gün',
  stale: '7 gündən çox',
  never: 'Yoxdur',
}

const PAGE_SIZES = [10, 25, 50]

/** «2 şirkətin», «Pizza Time şirkətinin» — the attention banner's second sentence. */
function firstScanLine(names: string[]): string {
  if (names.length === 1) return `${names[0]} şirkətinin ilk skanını izləyin.`
  if (names.length === 2) return `${names[0]} və ${names[1]} şirkətlərinin ilk skanını izləyin.`
  return `${names[0]}, ${names[1]} və daha ${names.length - 2} şirkətin ilk skanını izləyin.`
}

/**
 * «Şirkətlər» — the redesigned list (Figma: Premium admin paneli + its eight states).
 *
 * The whole list is one request (a few dozen companies at most), so search, filters, sorting and paging are
 * done here, on what is already loaded; the server is asked again only by «Yenilə», after an action, or by
 * the export, which builds its workbook from the server's own numbers.
 */
export function TenantsListPage() {
  const navigate = useNavigate()
  const [params, setParams] = useSearchParams()
  const [rows, setRows] = useState<SuperTenant[] | null>(null)
  const [load, setLoad] = useState<Load>('loading')
  const [loadedAt, setLoadedAt] = useState<Date | null>(null)
  const abort = useRef<AbortController | null>(null)

  // Filters live in the URL, so a link from the global search or the attention banner opens the same view,
  // and Back returns to it.
  const q = params.get('q') ?? ''
  const status = (params.get('status') ?? '') as Status
  const scan = (params.get('scan') ?? '') as ScanFilter
  const industry = params.get('industry') ?? ''
  const plan = params.get('plan') ?? ''
  const admin = (params.get('admin') ?? '') as AdminFilter

  const [sort, setSort] = useState<{ key: SortKey; dir: 1 | -1 }>({ key: 'default', dir: 1 })
  const [page, setPage] = useState(1)
  const [pageSize, setPageSize] = useState(10)
  const [selected, setSelected] = useState<Set<string>>(new Set())
  const [justDeactivated, setJustDeactivated] = useState<string[] | null>(null)
  const [bulkBusy, setBulkBusy] = useState(false)
  const [notice, setNotice] = useState<string | null>(null)
  const [exporting, setExporting] = useState(false)

  const setParam = useCallback((patch: Record<string, string>) => {
    setParams((prev) => {
      const next = new URLSearchParams(prev)
      for (const [k, v] of Object.entries(patch)) {
        if (v) next.set(k, v)
        else next.delete(k)
      }
      return next
    }, { replace: true })
    setPage(1)
  }, [setParams])

  const refresh = useCallback(async () => {
    abort.current?.abort()
    const controller = new AbortController()
    abort.current = controller
    setLoad('loading')
    try {
      const { status: code, data } = await getSuperTenants(controller.signal)
      if (controller.signal.aborted) return
      if (code === 200 && Array.isArray(data)) {
        setRows(data)
        setLoad('ready')
        setLoadedAt(new Date())
        announceTenantsChanged(data)
        // A company that is gone takes its selection with it.
        setSelected((prev) => new Set([...prev].filter((id) => data.some((t) => t.id === id))))
      } else {
        setLoad('error')
        if (code === 403) setNotice('İcazəniz yoxdur')
      }
    } catch {
      if (controller.signal.aborted) return
      setLoad('error')
    }
  }, [])

  useEffect(() => {
    void refresh()
    return () => abort.current?.abort()
  }, [refresh])

  function stopLoading() {
    abort.current?.abort()
    setLoad(rows ? 'ready' : 'stopped')
  }

  const actions = useTenantDialogs({ onChanged: refresh })

  const today = bakuToday()
  const all = rows ?? []

  // ── counts for the tabs and the cards ────────────────────────────────────────────────────────
  const activeCount = all.filter((t) => t.isActive).length
  const passiveCount = all.length - activeCount
  const totalPeople = all.reduce((s, t) => s + t.employeeCount, 0)
  const totalSites = all.reduce((s, t) => s + t.locationCount, 0)
  const withSites = all.filter((t) => t.locationCount > 0).length
  // «7 / 9» — of all companies, how many recorded a scan today (a company switched off this afternoon did
  // scan this morning, and the card says so, as the design keeps 7 / 9 after three are made passive).
  const scannedToday = all.filter((t) => t.scannedToday).length
  const neverScanned = all.filter((t) => t.isActive && !t.lastScanDate)

  // ── filtering, sorting, paging ───────────────────────────────────────────────────────────────
  const filtered = useMemo(() => {
    return all.filter((t) => {
      if (status === 'active' && !t.isActive) return false
      if (status === 'passive' && t.isActive) return false
      if (industry && t.industry !== industry) return false
      if (plan && (t.plan ?? '—') !== plan) return false
      if (admin === 'assigned' && !t.hasAdmin) return false
      if (admin === 'missing' && t.hasAdmin) return false
      if (scan) {
        const last = t.lastScanDate
        if (scan === 'never' && last) return false
        if (scan === 'today' && last !== today) return false
        if (scan === 'week' && (!last || daysBetween(last, today) > 7)) return false
        if (scan === 'stale' && (!last || daysBetween(last, today) <= 7)) return false
      }
      return matchesSearch(q, t.displayName, t.slug, t.taxId, t.contactName, t.contactEmail)
    })
  }, [all, status, industry, plan, admin, scan, q, today])

  const sorted = useMemo(() => {
    if (sort.key === 'default') return filtered
    const list = [...filtered]
    list.sort((a, b) => {
      let n = 0
      if (sort.key === 'name') n = a.displayName.localeCompare(b.displayName, 'az')
      else if (sort.key === 'employees') n = a.employeeCount - b.employeeCount
      else if (sort.key === 'locations') n = a.locationCount - b.locationCount
      else if (sort.key === 'scan') n = (a.lastScanDate ?? '').localeCompare(b.lastScanDate ?? '')
      return n * sort.dir
    })
    return list
  }, [filtered, sort])

  const pages = Math.max(1, Math.ceil(sorted.length / pageSize))
  const current = Math.min(page, pages)
  const shown = sorted.slice((current - 1) * pageSize, current * pageSize)
  const from = sorted.length === 0 ? 0 : (current - 1) * pageSize + 1
  const to = Math.min(sorted.length, current * pageSize)

  const chips: { key: string; label: string; clear: () => void }[] = []
  if (status) chips.push({ key: 'status', label: `Status: ${status === 'active' ? 'Aktiv' : 'Passiv'}`, clear: () => setParam({ status: '' }) })
  if (scan) chips.push({ key: 'scan', label: `Son skan: ${SCAN_LABEL[scan]}`, clear: () => setParam({ scan: '' }) })
  if (industry) chips.push({ key: 'industry', label: `Sahə: ${industry}`, clear: () => setParam({ industry: '' }) })
  if (plan) chips.push({ key: 'plan', label: `Plan: ${plan}`, clear: () => setParam({ plan: '' }) })
  if (admin) chips.push({ key: 'admin', label: admin === 'assigned' ? 'Admin: təyin edilib' : 'Admin: təyin edilməyib', clear: () => setParam({ admin: '' }) })
  const extraCount = [industry, plan, admin].filter(Boolean).length
  const filtersOn = chips.length > 0 || q.trim().length > 0
  const clearFilters = () => setParam({ q: '', status: '', scan: '', industry: '', plan: '', admin: '' })

  // ── selection ────────────────────────────────────────────────────────────────────────────────
  const selectedRows = all.filter((t) => selected.has(t.id))
  const pageIds = shown.map((t) => t.id)
  const pageAll = pageIds.length > 0 && pageIds.every((id) => selected.has(id))
  const pageSome = pageIds.some((id) => selected.has(id))

  function toggle(id: string, on: boolean) {
    setJustDeactivated(null)
    setSelected((prev) => {
      const next = new Set(prev)
      if (on) next.add(id)
      else next.delete(id)
      return next
    })
  }

  function togglePage(on: boolean) {
    setJustDeactivated(null)
    setSelected((prev) => {
      const next = new Set(prev)
      for (const id of pageIds) {
        if (on) next.add(id)
        else next.delete(id)
      }
      return next
    })
  }

  function clearSelection() {
    setSelected(new Set())
    setJustDeactivated(null)
  }

  async function activateSelected(ids: string[]) {
    setBulkBusy(true)
    const { status: code, data } = await bulkSetTenantActive(ids, true)
    setBulkBusy(false)
    if (code === 200) {
      setJustDeactivated(null)
      await refresh()
    } else {
      actions.setError(errorText(data, 'Aktiv edilmədi'))
    }
  }

  async function exportRows(ids?: string[]) {
    setExporting(true)
    const ok = await downloadTenantsExport(ids)
    setExporting(false)
    if (!ok) actions.setError('Fayl hazırlanmadı')
  }

  function headerSort(key: SortKey) {
    setSort((s) => {
      if (s.key !== key) return { key, dir: 1 }
      if (s.dir === 1) return { key, dir: -1 }
      return { key: 'default', dir: 1 }
    })
  }

  const allSelectedPassive = selectedRows.length > 0 && selectedRows.every((t) => !t.isActive)
  const loading = load === 'loading'
  const failed = load === 'error' || load === 'stopped'

  return (
    <div>
      {/* «Səhifə başlığı» */}
      <div className="opx-head">
        <div className="opx-head-t">
          <h1 className="opx-title">Şirkətlər</h1>
          <p className="opx-sub">Bütün şirkətləri bir mərkəzdən idarə edin və fəaliyyətini izləyin.</p>
        </div>
        <div className="opx-head-actions">
          <button type="button" className="opx-btn soft" style={{ width: 102, justifyContent: 'center' }} disabled={loading} onClick={() => void refresh()}>
            Yenilə
          </button>
          <button
            type="button"
            className="opx-btn icon-left"
            style={{ width: 132 }}
            disabled={exporting || all.length === 0}
            onClick={() => void exportRows(filtersOn ? sorted.map((t) => t.id) : undefined)}
            title={filtersOn ? 'Filtrə uyğun şirkətləri Excel faylı kimi yüklə' : 'Bütün şirkətləri Excel faylı kimi yüklə'}
          >
            <Icon name="download" />
            {exporting ? 'Hazırlanır…' : 'İxrac et'}
          </button>
          {actions.canManage && (
            <Link to="/tenants/new" className="opx-btn primary icon-left" style={{ width: 174 }}>
              <Icon name="plusWhite" />
              Yeni şirkət
            </Link>
          )}
        </div>
      </div>

      {/* «Ümumi göstəricilər» */}
      <div className="opx-kpis">
        <div className="opx-kpi dark">
          <div className="opx-kpi-l">Ümumi şirkət</div>
          <div className="opx-kpi-v">{rows ? fmtCount(all.length) : '—'}</div>
          <div className="opx-kpi-s">
            {!rows ? ' ' : passiveCount === 0 ? `${all.length} şirkətin hamısı aktivdir` : `${activeCount} aktiv · ${passiveCount} passiv şirkət`}
          </div>
          <Icon name="kpiBuildingDark" />
        </div>
        <div className="opx-kpi">
          <div className="opx-kpi-l">Ümumi işçi</div>
          <div className="opx-kpi-v">{rows ? fmtCount(totalPeople) : '—'}</div>
          <div className="opx-kpi-s">Bütün şirkətlər üzrə</div>
          <Icon name="kpiUsers" />
        </div>
        <div className="opx-kpi">
          <div className="opx-kpi-l">Ümumi filial</div>
          <div className="opx-kpi-v">{rows ? fmtCount(totalSites) : '—'}</div>
          <div className="opx-kpi-s">{rows ? `${withSites} şirkət üzrə fəaliyyət göstərir` : ' '}</div>
          <Icon name="kpiGrid" />
        </div>
        <div className="opx-kpi">
          <div className="opx-kpi-l">Bu gün skan edən</div>
          <div className="opx-kpi-v">{rows ? `${scannedToday} / ${all.length}` : '—'}</div>
          <div className="opx-kpi-s">Şirkət üzrə · {fmtDayMonth(today)}</div>
          <Icon name="kpiClock" />
        </div>
      </div>

      {/* «Diqqət bildirişi» — and the same strip while loading or after a failure */}
      {loading && rows && (
        <div className="opx-banner blue" role="status">
          <Icon name="clockBlue" />
          <span className="grow"><b>Şirkətlər yenilənir.</b><span className="note">Yuxarıdakı göstəricilər son alınmış məlumatlardır.</span></span>
        </div>
      )}
      {failed && (
        <div className="opx-banner red" role="alert">
          <Icon name="warningRed" />
          <span className="grow">
            <b>{load === 'stopped' ? 'Yükləmə dayandırıldı.' : 'Bağlantı qurulmadı.'}</b>
            <span className="note">{rows ? 'Yuxarıdakı göstəricilər son alınmış məlumatlardır.' : 'Siyahı hələ yüklənməyib.'}</span>
          </span>
        </div>
      )}
      {!loading && !failed && neverScanned.length > 0 && (
        <div className="opx-banner amber">
          <Icon name="warningAmber" />
          <span className="grow">
            <b>{neverScanned.length} şirkətdə hələ skan yoxdur.</b>
            {firstScanLine(neverScanned.map((t) => t.displayName))}
          </span>
          <button
            type="button"
            className="opx-link"
            onClick={() => (neverScanned.length === 1 ? navigate(`/tenants/${neverScanned[0].id}`) : setParam({ scan: 'never', status: '' }))}
          >
            {neverScanned.length === 1 ? 'Şirkətə bax' : 'Şirkətlərə bax'}
            <Icon name="arrowAmber" />
          </button>
        </div>
      )}

      {(actions.error || notice) && (
        <div className="opx-banner red" role="alert">
          <Icon name="warningRed" />
          <span className="grow"><b style={{ marginRight: 0 }}>{actions.error ?? notice}</b></span>
          <button type="button" className="opx-clear" aria-label="Bağla" onClick={() => { actions.setError(null); setNotice(null) }}>×</button>
        </div>
      )}

      {/* «Şirkət siyahısı» */}
      <div className={`opx-list${loading || failed || (rows && sorted.length === 0) ? ' tall' : ''}`}>
        <div className="opx-tabs" role="tablist" aria-label="Status">
          {([['', 'Bütün şirkətlər', all.length], ['active', 'Aktiv', activeCount], ['passive', 'Passiv', passiveCount]] as const).map(([key, label, n]) => (
            <button
              key={key || 'all'}
              type="button"
              role="tab"
              aria-selected={status === key}
              className={`opx-tab${status === key ? ' on' : ''}`}
              onClick={() => setParam({ status: key })}
            >
              {label}
              <span className="opx-count">{rows ? n : '–'}</span>
            </button>
          ))}
          <span className="opx-tabs-end" title={loadedAt ? loadedAt.toLocaleTimeString('az-AZ', { hour: '2-digit', minute: '2-digit' }) : undefined}>
            Son yenilənmə: {loadedAt ? fmtDate(bakuToday()) : '—'}
          </span>
        </div>

        <div className="opx-toolbar">
          <label className="opx-field-search">
            <Icon name="topSearch" />
            <input
              type="search"
              value={q}
              placeholder="Şirkət adına görə axtar..."
              aria-label="Şirkət adına görə axtar"
              onChange={(e) => setParam({ q: e.target.value })}
            />
            {q && <button type="button" className="opx-clear" aria-label="Axtarışı təmizlə" onClick={() => setParam({ q: '' })}>×</button>}
          </label>
          <SelectBox label="Status" value={status} on={!!status} onChange={(v) => setParam({ status: v })} style={{ width: 176 }}>
            <option value="">Bütün statuslar</option>
            <option value="active">Aktiv</option>
            <option value="passive">Passiv</option>
          </SelectBox>
          <SelectBox label="Son skan tarixi" value={scan} on={!!scan} onChange={(v) => setParam({ scan: v })} style={{ width: 181 }}>
            <option value="">Son skan tarixi</option>
            <option value="today">Bu gün</option>
            <option value="week">Son 7 gün</option>
            <option value="stale">7 gündən çox</option>
            <option value="never">Skan yoxdur</option>
          </SelectBox>
          <MoreFilters
            industry={industry}
            plan={plan}
            admin={admin}
            count={extraCount}
            plans={Array.from(new Set(all.map((t) => t.plan ?? '—'))).sort()}
            onChange={setParam}
          />
          <span className="opx-result" aria-live="polite">
            {loading ? 'Yüklənir...' : failed ? 'Nəticə alınmadı' : `${sorted.length} nəticə`}
          </span>
        </div>

        {chips.length > 0 && (
          <div className="opx-chips">
            {chips.map((c) => (
              <button key={c.key} type="button" className="opx-chip" onClick={c.clear} aria-label={`${c.label} — filtri sil`}>
                {c.label}
                <span aria-hidden="true">×</span>
              </button>
            ))}
            <button type="button" className="opx-link" onClick={clearFilters}>Hamısını təmizlə</button>
            <span className="end">{chips.length} aktiv filtr</span>
          </div>
        )}

        {selected.size > 0 && !loading && !failed && (
          <div className="opx-bulk" role="region" aria-label="Seçilmiş şirkətlər üçün əməliyyatlar">
            {justDeactivated ? (
              <>
                <b>{justDeactivated.length} şirkət passiv edildi</b>
                <span className="muted">Seçim saxlanılıb</span>
              </>
            ) : (
              <>
                <b>{selected.size} şirkət seçilib</b>
                <button type="button" className="opx-link" onClick={clearSelection}>Seçimi ləğv et</button>
              </>
            )}
            <button type="button" className="opx-bulk-btn push" disabled={exporting} onClick={() => void exportRows([...selected])}>
              <Icon name="downloadBlue" />
              Seçilənləri ixrac et
            </button>
            {actions.canManage && (justDeactivated ? (
              <button type="button" className="opx-bulk-btn" disabled={bulkBusy} onClick={() => void activateSelected(justDeactivated)}>
                <Icon name="chevronDownBlue" />
                {bulkBusy ? 'Qaytarılır…' : 'Geri qaytar'}
              </button>
            ) : allSelectedPassive ? (
              <button type="button" className="opx-bulk-btn" disabled={bulkBusy} onClick={() => void activateSelected(selectedRows.map((t) => t.id))}>
                <Icon name="chevronDownBlue" />
                {bulkBusy ? 'Aktiv edilir…' : 'Aktiv et'}
              </button>
            ) : (
              <button
                type="button"
                className="opx-bulk-btn"
                disabled={bulkBusy}
                onClick={() => actions.open.deactivate(selectedRows.filter((t) => t.isActive), (ids) => setJustDeactivated(ids))}
              >
                <Icon name="chevronDownBlue" />
                Passiv et
              </button>
            ))}
          </div>
        )}

        <div className="opx-table-scroll">
          <div className="opx-table" role="table" aria-label="Şirkətlər" aria-busy={loading}>
            <div
              className={`opx-tr opx-thead${selected.size > 0 && !loading && !failed ? ' after-bulk' : chips.length > 0 ? ' after-chips' : ''}`}
              role="row"
            >
              <div className="opx-cell-check" role="columnheader">
                <Check
                  label="Səhifədəki bütün şirkətləri seç"
                  checked={pageAll}
                  some={pageSome}
                  onChange={(on) => togglePage(on && !pageAll)}
                />
              </div>
              <div role="columnheader" aria-sort={sort.key === 'name' ? (sort.dir === 1 ? 'ascending' : 'descending') : 'none'}>
                <button type="button" className="opx-sort" onClick={() => headerSort('name')}>
                  Şirkət
                  <Icon name="sort" style={sort.key === 'name' ? { transform: sort.dir === 1 ? 'none' : 'scaleY(-1)' } : undefined} />
                </button>
              </div>
              <div role="columnheader"><button type="button" className="opx-sort" onClick={() => headerSort('employees')}>İşçi sayı</button></div>
              <div role="columnheader"><button type="button" className="opx-sort" onClick={() => headerSort('locations')}>Filial</button></div>
              <div role="columnheader"><button type="button" className="opx-sort" onClick={() => headerSort('scan')}>Son skan</button></div>
              <div role="columnheader">Status</div>
              <div role="columnheader">Əməliyyat</div>
            </div>

            {loading && Array.from({ length: 7 }, (_, i) => (
              <div key={i} className="opx-tr opx-skel-row" aria-hidden="true">
                <div />
                <div><span className="opx-skel" style={{ width: 210 }} /></div>
                <div><span className="opx-skel" style={{ width: 38 }} /></div>
                <div><span className="opx-skel" style={{ width: 30 }} /></div>
                <div><span className="opx-skel" style={{ width: 99 }} /></div>
                <div><span className="opx-skel" style={{ width: 65 }} /></div>
                <div><span className="opx-skel" style={{ width: 73 }} /></div>
              </div>
            ))}

            {!loading && !failed && shown.map((t) => {
              const sel = selected.has(t.id)
              return (
                <div key={t.id} className={`opx-tr opx-row${sel ? ' sel' : ''}`} role="row">
                  <div className="opx-cell-check" role="cell">
                    <Check label={`${t.displayName} — seç`} checked={sel} onChange={(on) => toggle(t.id, on)} />
                  </div>
                  <div className="opx-name" role="cell">
                    <Link to={`/tenants/${t.id}`} title={t.displayName}>{t.displayName}</Link>
                    <span>
                      {fmtDate(t.createdAtUtc.slice(0, 10))} tarixindən
                      {!t.hasAdmin && <em style={{ fontStyle: 'normal', color: '#8c6016' }}> · admin təyin edilməyib</em>}
                    </span>
                  </div>
                  <div role="cell">
                    {fmtCount(t.employeeCount)}
                    {t.maxEmployees != null && (
                      <span style={{ fontSize: 12, fontWeight: 400, color: t.employeeCount > t.maxEmployees ? '#b93838' : '#68788e' }}> /{t.maxEmployees}</span>
                    )}
                  </div>
                  <div role="cell">{fmtCount(t.locationCount)}</div>
                  <div role="cell">
                    {t.lastScanDate ? fmtDate(t.lastScanDate) : <span className="opx-pill wait">Hələ skan yoxdur</span>}
                  </div>
                  <div role="cell"><StatusPill active={t.isActive} /></div>
                  <div role="cell" className="acts">
                    <button type="button" className="opx-icon-btn" aria-label={`${t.displayName} — şirkəti aç`} onClick={() => navigate(`/tenants/${t.id}`)}>
                      <Icon name="arrowBlue" />
                    </button>
                    <ActionMenu label={`${t.displayName} — əlavə əməliyyatlar`} items={actions.menuFor(t)} />
                  </div>
                </div>
              )
            })}
          </div>
        </div>

        {/* Nothing to show — because of the filters, or because there is nothing yet. */}
        {!loading && !failed && rows && sorted.length === 0 && (
          all.length > 0 ? (
            <div className="opx-state">
              <div className="opx-state-ico"><Icon name="search26" /></div>
              <h3>Uyğun şirkət tapılmadı</h3>
              <p>Seçdiyiniz filtrlərə uyğun şirkət yoxdur.</p>
              <p>Statusu dəyişin və ya bütün filtrləri təmizləyin.</p>
              <button type="button" className="opx-btn primary" onClick={clearFilters}>Filtrləri təmizlə</button>
              <small>Heç bir şirkət silinməyib.</small>
            </div>
          ) : (
            <div className="opx-state">
              <div className="opx-state-ico"><Icon name="search26" /></div>
              <h3>Hələ şirkət yoxdur</h3>
              <p>İlk şirkəti yaradın — məsul şəxsə giriş dəvəti göndəriləcək.</p>
              {actions.canManage && (
                <Link to="/tenants/new" className="opx-btn primary icon-left" style={{ marginTop: 27 }}>
                  <Icon name="plusWhite" />
                  Yeni şirkət
                </Link>
              )}
            </div>
          )
        )}

        {failed && (
          <div className="opx-state error">
            <div className="opx-state-ico"><Icon name="warningRed26" /></div>
            <h3>{load === 'stopped' ? 'Yükləmə dayandırıldı' : 'Şirkət siyahısı yüklənmədi'}</h3>
            {load === 'stopped' ? (
              <p>Siyahını istədiyiniz vaxt yenidən yükləyə bilərsiniz.</p>
            ) : (
              <>
                <p>Bağlantını yoxlayın və yenidən cəhd edin.</p>
                <p>Məlumatlarınız dəyişdirilməyib.</p>
              </>
            )}
            <button type="button" className="opx-btn primary" style={{ minWidth: 200 }} onClick={() => void refresh()}>
              {load === 'stopped' ? 'Yenidən yüklə' : 'Yenidən cəhd et'}
            </button>
            <small>Problem davam edərsə, dəstək mərkəzinə müraciət edin.</small>
          </div>
        )}

        {loading && (
          <div className="opx-loadfoot">
            <span>Məlumatlar yüklənir…</span>
            <button type="button" className="opx-link" onClick={stopLoading}>Yükləməni dayandır</button>
          </div>
        )}

        {!loading && !failed && sorted.length > 0 && (
          <div className="opx-pager">
            <span>
              {fmtCount(all.length)} şirkətdən {from === to ? `${from}-i` : `${from}–${to}`} göstərilir
              {selected.size > 0 && ` · ${selected.size}-${selected.size === 1 ? 'i' : 'ü'} seçilib`}
            </span>
            <span className="grow" />
            <span className="size">
              Sətir sayı:
              <SelectBox small label="Sətir sayı" value={String(pageSize)} onChange={(v) => { setPageSize(Number(v)); setPage(1) }} style={{ width: 68 }}>
                {PAGE_SIZES.map((n) => <option key={n} value={n}>{n}</option>)}
              </SelectBox>
            </span>
            <button type="button" className="opx-page" aria-label="Əvvəlki səhifə" disabled={current <= 1} onClick={() => setPage(current - 1)}>
              <Icon name="pageLeft" />
            </button>
            {pageButtons(current, pages).map((p, i) => p === 0 ? (
              <span key={`gap-${i}`} style={{ width: 20, textAlign: 'center' }}>…</span>
            ) : (
              <button
                key={p}
                type="button"
                className={`opx-page${p === current ? ' cur' : ''}`}
                aria-current={p === current ? 'page' : undefined}
                onClick={() => setPage(p)}
              >
                {p}
              </button>
            ))}
            <button type="button" className="opx-page" aria-label="Növbəti səhifə" disabled={current >= pages} onClick={() => setPage(current + 1)}>
              <Icon name="pageRight" />
            </button>
          </div>
        )}
      </div>

      {/* «Filtrlər haqqında məlumat» */}
      {!loading && !failed && filtersOn && sorted.length > 0 && all.length > sorted.length && (
        <div className="opx-note">
          <div>
            <b>Yalnız seçilmiş şərtlərə uyğun şirkət göstərilir.</b>
            <p>{all.length - sorted.length} şirkət filtrlərə görə gizlədilir. Bütün şirkətləri görmək üçün filtrləri təmizləyin.</p>
          </div>
          <button type="button" className="opx-link" onClick={clearFilters}>Filtrləri təmizlə →</button>
        </div>
      )}

      {actions.dialogs}
    </div>
  )
}

/** 1 … 4 5 6 … 12 — at most seven buttons; 0 stands for a gap. */
function pageButtons(current: number, pages: number): number[] {
  if (pages <= 7) return Array.from({ length: pages }, (_, i) => i + 1)
  const out = new Set([1, pages, current - 1, current, current + 1])
  const list = [...out].filter((p) => p >= 1 && p <= pages).sort((a, b) => a - b)
  const withGaps: number[] = []
  list.forEach((p, i) => {
    if (i > 0 && p - list[i - 1] > 1) withGaps.push(0)
    withGaps.push(p)
  })
  return withGaps
}

/** «Filtrlər» — the filters the toolbar has no room for: sector, plan, whether the company has an owner yet. */
function MoreFilters({ industry, plan, admin, count, plans, onChange }: {
  industry: string
  plan: string
  admin: AdminFilter
  count: number
  plans: string[]
  onChange: (patch: Record<string, string>) => void
}) {
  const [open, setOpen] = useState(false)
  const [industries, setIndustries] = useState<string[]>([])
  const wrap = useRef<HTMLDivElement>(null)
  useDismiss(open, () => setOpen(false), wrap)

  useEffect(() => {
    if (!open || industries.length > 0) return
    void getIndustries().then(({ status, data }) => { if (status === 200 && Array.isArray(data)) setIndustries(data) })
  }, [open, industries.length])

  return (
    <div ref={wrap} style={{ position: 'relative' }}>
      <button
        type="button"
        className={`opx-filter-btn${count > 0 ? ' on' : ''}`}
        aria-haspopup="dialog"
        aria-expanded={open}
        onClick={() => setOpen((v) => !v)}
      >
        <Icon name="filter" />
        Filtrlər
        {count > 0 && <span className="n">{count}</span>}
      </button>
      {open && (
        <div className="opx-pop opx-filters-pop" role="dialog" aria-label="Əlavə filtrlər" style={{ top: 48, left: 0 }}>
          <h4>Əlavə filtrlər</h4>
          <label className="lbl" htmlFor="opx-f-ind">Fəaliyyət sahəsi</label>
          <span className="opx-select-wrap">
            <select id="opx-f-ind" className={`opx-select${industry ? ' on' : ''}`} value={industry} onChange={(e) => onChange({ industry: e.target.value })}>
              <option value="">Bütün sahələr</option>
              {industries.map((i) => <option key={i} value={i}>{i}</option>)}
            </select>
            <Icon name="chevronDown" />
          </span>
          <label className="lbl" htmlFor="opx-f-plan">Plan</label>
          <span className="opx-select-wrap">
            <select id="opx-f-plan" className={`opx-select${plan ? ' on' : ''}`} value={plan} onChange={(e) => onChange({ plan: e.target.value })}>
              <option value="">Bütün planlar</option>
              {plans.map((p) => <option key={p} value={p}>{p === '—' ? 'Plan təyin olunmayıb' : p}</option>)}
            </select>
            <Icon name="chevronDown" />
          </span>
          <label className="lbl" htmlFor="opx-f-admin">Admin</label>
          <span className="opx-select-wrap">
            <select id="opx-f-admin" className={`opx-select${admin ? ' on' : ''}`} value={admin} onChange={(e) => onChange({ admin: e.target.value })}>
              <option value="">Hamısı</option>
              <option value="assigned">Admin təyin edilib</option>
              <option value="missing">Admin təyin edilməyib</option>
            </select>
            <Icon name="chevronDown" />
          </span>
          <div className="foot">
            <button type="button" className="opx-link" onClick={() => onChange({ industry: '', plan: '', admin: '' })}>Təmizlə</button>
            <button type="button" className="opx-btn primary" style={{ height: 36 }} onClick={() => setOpen(false)}>Bağla</button>
          </div>
        </div>
      )}
    </div>
  )
}
