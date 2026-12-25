import { useCallback, useEffect, useState } from 'react'
import { Link, useNavigate, useParams, useSearchParams } from 'react-router-dom'
import {
  NON_PAYING_PLAN,
  getSuperTenantDetail,
  getTenantEmployees,
  getTenantLocations,
  getTenantScans,
  type SuperTenantDetail,
  type TenantEmployeesPage,
  type TenantLocationRow,
  type TenantScanRow,
} from '../../../api/admin'
import { fmtDate, fmtFullDateTime, fmtPhone, fmtTime } from '../../../lib/format'
import { formatMoney } from '../../../lib/money'
import { Icon, Modal, SelectBox, StatusPill, bakuToday, fmtCount, fmtLongDay, useDialogId, dayOfInstant } from '../ui'
import { useTenantDialogs } from './TenantDialogs'
import { FeaturesCard } from './FeaturesCard'
import { announceTenantsChanged, type TenantRef } from './shared'

type Tab = 'overview' | 'employees' | 'locations' | 'settings'

const AUDIT_LABELS: Record<string, string> = {
  TenantCreated: 'Şirkət yaradıldı',
  TenantEnabled: 'Aktiv edildi',
  TenantDisabled: 'Passiv edildi',
  TenantBrandingChanged: 'Brendinq dəyişdi',
  TenantPlanChanged: 'Plan dəyişdi',
  TenantFeatureChanged: 'Funksiya dəyişdi',
  TenantProfileChanged: 'Profil dəyişdi',
  TenantInviteSent: 'Dəvət göndərildi',
  TenantInviteIssued: 'Dəvət hazırlandı',
  TenantAdminCreated: 'Admin əlavə edildi',
  TenantAdminClaimed: 'Admin təyin edildi',
  ImpersonationStarted: 'Dəstək sessiyası',
  ViewStarted: 'Baxış sessiyası',
}

const ROLE_LABEL: Record<string, string> = { Admin: 'Admin', Manager: 'Menecer', Employee: 'İşçi' }

/**
 * «Şirkət detalları» (Figma 6:435) — one company: its numbers, its people, its branches and its settings.
 * The overview is the design's four cards; the tabs behind it are the lists those cards point at, and the
 * settings tab gathers every action the console can take on the company.
 */
export function TenantDetailPage() {
  const { id = '' } = useParams()
  const navigate = useNavigate()
  const [params, setParams] = useSearchParams()
  const tab = (['overview', 'employees', 'locations', 'settings'].includes(params.get('tab') ?? '') ? params.get('tab') : 'overview') as Tab
  const [t, setT] = useState<SuperTenantDetail | null>(null)
  const [failed, setFailed] = useState<string | null>(null)
  const [scansOpen, setScansOpen] = useState(false)

  const load = useCallback(async () => {
    const { status, data } = await getSuperTenantDetail(id)
    if (status === 200 && data && !('error' in data)) {
      setT(data)
      setFailed(null)
    } else {
      setFailed(status === 404 ? 'Şirkət tapılmadı' : status === 403 ? 'İcazəniz yoxdur' : 'Şirkət yüklənmədi')
    }
  }, [id])

  useEffect(() => { void load() }, [load])

  const actions = useTenantDialogs({
    onChanged: async () => { await load(); announceTenantsChanged() },
    onDeleted: () => navigate('/tenants'),
  })

  const setTab = (next: Tab) => setParams(next === 'overview' ? {} : { tab: next }, { replace: true })

  if (failed && !t) {
    return (
      <div>
        <Link to="/tenants" className="opx-back"><Icon name="backLeft" />Şirkətlərə qayıt</Link>
        <div className="opx-list tall" style={{ marginTop: 20 }}>
          <div className="opx-state error">
            <div className="opx-state-ico"><Icon name="warningRed26" /></div>
            <h3>{failed}</h3>
            <p>Bağlantını yoxlayın və yenidən cəhd edin.</p>
            <button type="button" className="opx-btn primary" style={{ minWidth: 200 }} onClick={() => void load()}>Yenidən cəhd et</button>
          </div>
        </div>
      </div>
    )
  }

  if (!t) {
    return (
      <div aria-busy="true">
        <Link to="/tenants" className="opx-back"><Icon name="backLeft" />Şirkətlərə qayıt</Link>
        <div style={{ marginTop: 22 }}><span className="opx-skel" style={{ width: 320, height: 30 }} /></div>
        <div className="opx-kpis three" style={{ marginTop: 40 }}>
          {[0, 1, 2].map((i) => <div key={i} className="opx-kpi"><span className="opx-skel" style={{ width: 120, marginTop: 8 }} /></div>)}
        </div>
      </div>
    )
  }

  const ref: TenantRef = t
  const since = fmtDate(dayOfInstant(t.createdAtUtc))

  return (
    <div>
      {/* «Şirkət başlığı» */}
      <div className="opx-dhead">
        <div className="opx-dhead-t">
          <Link to="/tenants" className="opx-back"><Icon name="backLeft" />Şirkətlərə qayıt</Link>
          <h1>
            <span title={t.displayName}>{t.displayName}</span>
            <StatusPill active={t.isActive} plain />
          </h1>
          <div className="sub">{since} tarixindən platformada</div>
        </div>
        <div className="opx-head-actions">
          {actions.canManage && (
            <button type="button" className="opx-btn" onClick={() => actions.open.edit(ref)}>Redaktə et</button>
          )}
          {t.isActive ? (
            actions.canImpersonate ? (
              <button type="button" className="opx-btn primary" disabled={actions.busy === t.id} onClick={() => void actions.open.impersonate(ref)}>
                <Icon name="arrowWhite" />
                {t.hasAdmin ? 'Şirkətə daxil ol' : 'Şirkəti qur'}
              </button>
            ) : t.hasAdmin ? (
              <button type="button" className="opx-btn primary" onClick={() => void actions.open.view(ref)}>
                <Icon name="arrowWhite" />
                Şirkətə bax
              </button>
            ) : null
          ) : actions.canManage ? (
            <button type="button" className="opx-btn primary" disabled={actions.busy === t.id} onClick={() => void actions.open.activate(ref)}>
              Aktiv et
            </button>
          ) : null}
        </div>
      </div>

      {actions.error && (
        <div className="opx-banner red" role="alert">
          <Icon name="warningRed" />
          <span className="grow"><b style={{ marginRight: 0 }}>{actions.error}</b></span>
          <button type="button" className="opx-clear" aria-label="Bağla" onClick={() => actions.setError(null)}>×</button>
        </div>
      )}

      {/* «Şirkət göstəriciləri» */}
      <div className="opx-kpis three">
        <div className="opx-kpi dark">
          <div className="opx-kpi-l">İşçi sayı</div>
          <div className="opx-kpi-v">{fmtCount(t.employeeCount)}</div>
          <div className="opx-kpi-s">Şirkət üzrə ümumi işçi</div>
          <Icon name="kpiUsersDark" />
        </div>
        <div className="opx-kpi">
          <div className="opx-kpi-l">Filial sayı</div>
          <div className="opx-kpi-v">{fmtCount(t.locationCount)}</div>
          <div className="opx-kpi-s">Şirkətə aid bütün filiallar</div>
          <Icon name="kpiBuilding" />
        </div>
        <div className="opx-kpi">
          <div className="opx-kpi-l">Son skan</div>
          <div className="opx-kpi-v small">{t.lastScanDate ? fmtDate(t.lastScanDate) : '—'}</div>
          <div className="opx-kpi-s">{t.lastScanDate ? 'Son qeydə alınmış skan tarixi' : 'Hələ skan yoxdur'}</div>
          <Icon name="kpiClock" />
        </div>
      </div>

      {/* «Şirkət bölmələri» */}
      <div className="opx-dtabs" role="tablist" aria-label="Şirkət bölmələri">
        {([
          ['overview', 'Ümumi baxış', null],
          ['employees', 'İşçilər', t.employeeCount],
          ['locations', 'Filiallar', t.locationCount],
          ['settings', 'Parametrlər', null],
        ] as const).map(([key, label, n]) => (
          <button key={key} type="button" role="tab" aria-selected={tab === key} className={`opx-dtab${tab === key ? ' on' : ''}`} onClick={() => setTab(key)}>
            {label}
            {n != null && <em>{fmtCount(n)}</em>}
          </button>
        ))}
      </div>

      {tab === 'overview' && <Overview t={t} onTab={setTab} onScans={() => setScansOpen(true)} />}
      {tab === 'employees' && <EmployeesTab tenantId={t.id} />}
      {tab === 'locations' && <LocationsTab tenantId={t.id} />}
      {tab === 'settings' && <SettingsTab t={t} actions={actions} onFeaturesChanged={async () => { await load(); announceTenantsChanged() }} />}

      {scansOpen && <ScansDialog tenant={t} onClose={() => setScansOpen(false)} />}
      {actions.dialogs}
    </div>
  )
}

function Overview({ t, onTab, onScans }: { t: SuperTenantDetail; onTab: (tab: Tab) => void; onScans: () => void }) {
  return (
    <div style={{ display: 'flex', flexDirection: 'column', gap: 24 }}>
      <div className="opx-dgrid">
        {/* «Şirkət məlumatları» */}
        <div className="opx-card" style={{ padding: '19px 23px 25px' }}>
          <h2 className="opx-card-t">Şirkət məlumatları</h2>
          <p className="opx-card-s">Şirkət haqqında əsas məlumatlar</p>
          <div className="opx-kv">
            <div><span>Şirkət adı</span><span>{t.displayName}</span></div>
            <div><span>Qeydiyyat tarixi</span><span>{fmtLongDay(dayOfInstant(t.createdAtUtc))}</span></div>
            <div><span>Status</span><span className={t.isActive ? 'ok' : 'off'}>{t.isActive ? 'Aktiv' : 'Passiv'}</span></div>
            <div><span>İşçi / filial</span><span>{fmtCount(t.employeeCount)} işçi / {fmtCount(t.locationCount)} filial</span></div>
          </div>
        </div>

        {/* «Skan məlumatları» */}
        <div className="opx-card opx-scan">
          <div className="opx-scan-h">
            <span className="opx-ibox"><Icon name="clockBlue" /></span>
            <h3>Skan məlumatı</h3>
          </div>
          <div className="l">Son qeydə alınmış fəaliyyət</div>
          <div className="v">{t.lastScanDate ? fmtLongDay(t.lastScanDate) : 'Hələ skan yoxdur'}</div>
          <hr />
          <div className="l2">Şirkətin statusu</div>
          <div className={`st ${t.isActive ? 'ok' : 'off'}`}>{t.isActive ? 'Aktiv' : 'Passiv'}</div>
          <button type="button" className="opx-link" onClick={onScans} disabled={!t.lastScanDate}>
            Bütün skanlara bax
            <Icon name="arrowBlue" />
          </button>
        </div>
      </div>

      <div className="opx-dgrid">
        {/* «İdarəetmə keçidləri» */}
        <div className="opx-card" style={{ padding: '19px 23px 16px' }}>
          <h2 className="opx-card-t">Şirkəti idarə et</h2>
          <p className="opx-card-s" style={{ marginTop: 5 }}>Əsas idarəetmə bölmələrinə sürətli keçid</p>
          <div className="opx-links">
            <button type="button" className="opx-links-item" onClick={() => onTab('employees')}>
              <span className="opx-sbox"><Icon name="usersBlue" /></span>
              <span className="opx-links-t">
                <span className="txt">
                  <b>İşçilər</b>
                  <span>{fmtCount(t.employeeCount)} işçinin siyahısı və idarə edilməsi</span>
                </span>
                <Icon name="chevronRight" />
              </span>
            </button>
            <button type="button" className="opx-links-item" onClick={() => onTab('locations')}>
              <span className="opx-sbox"><Icon name="buildingBlue" /></span>
              <span className="opx-links-t">
                <span className="txt">
                  <b>Filiallar</b>
                  <span>{fmtCount(t.locationCount)} filialın siyahısı və idarə edilməsi</span>
                </span>
                <Icon name="chevronRight" />
              </span>
            </button>
            <button type="button" className="opx-links-item" onClick={() => onTab('settings')}>
              <span className="opx-sbox"><Icon name="shieldBlue" /></span>
              <span className="opx-links-t">
                <span className="txt">
                  <b>Şirkət parametrləri</b>
                  <span>Şirkət məlumatları və giriş səlahiyyətləri</span>
                </span>
                <Icon name="chevronRight" />
              </span>
            </button>
          </div>
        </div>

        {/* «Fəaliyyət tarixçəsi» */}
        <div className="opx-card" style={{ padding: '19px 23px 22px', display: 'flex', flexDirection: 'column' }}>
          <h2 className="opx-card-t">Qeyd edilmiş tarixlər</h2>
          <p className="opx-card-s">Mövcud məlumatlar əsasında</p>
          <div className="opx-dates">
            <div className="opx-date">
              <span className="opx-ibox"><Icon name="clockBlue" /></span>
              <div><b>Son skan</b><span>{t.lastScanDate ? fmtLongDay(t.lastScanDate) : 'Hələ skan yoxdur'}</span></div>
            </div>
            <div className="opx-date">
              <span className="opx-ibox"><Icon name="buildingBlue" /></span>
              <div><b>Platformada qeydiyyat</b><span>{fmtLongDay(dayOfInstant(t.createdAtUtc))}</span></div>
            </div>
          </div>
          <div className="opx-dates-foot">Məlumat tarixi: {fmtDate(bakuToday())}</div>
        </div>
      </div>
    </div>
  )
}

function EmployeesTab({ tenantId }: { tenantId: string }) {
  const [q, setQ] = useState('')
  const [debounced, setDebounced] = useState('')
  const [status, setStatus] = useState<'active' | 'inactive' | 'all'>('active')
  const [page, setPage] = useState(1)
  const [data, setData] = useState<TenantEmployeesPage | null>(null)
  const [loading, setLoading] = useState(true)
  const [failed, setFailed] = useState(false)
  const pageSize = 25

  useEffect(() => {
    const h = setTimeout(() => setDebounced(q.trim()), 250)
    return () => clearTimeout(h)
  }, [q])

  useEffect(() => { setPage(1) }, [debounced, status])

  useEffect(() => {
    let cancelled = false
    setLoading(true)
    void getTenantEmployees(tenantId, { q: debounced || undefined, status, page, pageSize }).then(({ status: code, data: d }) => {
      if (cancelled) return
      setLoading(false)
      if (code === 200 && d && 'rows' in d) { setData(d); setFailed(false) } else setFailed(true)
    })
    return () => { cancelled = true }
  }, [tenantId, debounced, status, page])

  const pages = data ? Math.max(1, Math.ceil(data.total / pageSize)) : 1

  return (
    <div className="opx-list">
      <div className="opx-toolbar" style={{ paddingBottom: 14 }}>
        <label className="opx-field-search">
          <Icon name="topSearch" />
          <input type="search" value={q} placeholder="Ad, telefon və ya e-poçt üzrə axtar..." aria-label="İşçi axtar" onChange={(e) => setQ(e.target.value)} />
        </label>
        <SelectBox label="Status" value={status} on={status !== 'active'} onChange={(v) => setStatus(v as typeof status)} style={{ width: 176 }}>
          <option value="active">Aktiv işçilər</option>
          <option value="inactive">Deaktiv işçilər</option>
          <option value="all">Hamısı</option>
        </SelectBox>
        <span className="opx-result">{loading ? 'Yüklənir...' : failed ? 'Nəticə alınmadı' : `${fmtCount(data?.total ?? 0)} nəticə`}</span>
      </div>
      <div className="opx-table-scroll">
        <table className="opx-simple-table" style={{ minWidth: 860 }}>
          <thead>
            <tr><th style={{ paddingLeft: 22 }}>İşçi</th><th>Filial</th><th>Telefon</th><th>E-poçt</th><th>Rol</th><th>Status</th><th>Son aktivlik</th></tr>
          </thead>
          <tbody>
            {!loading && data?.rows.map((e) => (
              <tr key={e.id}>
                <td style={{ paddingLeft: 22 }}>
                  <span style={{ fontWeight: 600 }}>{e.fullName}</span>
                  {e.position && <span className="sub">{e.position}</span>}
                </td>
                <td className="muted">{e.locationName ?? '—'}</td>
                <td className="muted" style={{ whiteSpace: 'nowrap' }}>{fmtPhone(e.phone) ?? '—'}</td>
                <td className="muted">{e.email ?? '—'}</td>
                <td>{ROLE_LABEL[e.role] ?? e.role}</td>
                <td><StatusPill active={e.isActive} /></td>
                <td className="muted" style={{ whiteSpace: 'nowrap' }}>{e.lastActiveAtUtc ? fmtFullDateTime(e.lastActiveAtUtc) : '—'}</td>
              </tr>
            ))}
            {loading && Array.from({ length: 6 }, (_, i) => (
              <tr key={i} aria-hidden="true">
                <td style={{ paddingLeft: 22 }}><span className="opx-skel" style={{ width: 180 }} /></td>
                <td><span className="opx-skel" style={{ width: 90 }} /></td>
                <td><span className="opx-skel" style={{ width: 100 }} /></td>
                <td><span className="opx-skel" style={{ width: 120 }} /></td>
                <td><span className="opx-skel" style={{ width: 50 }} /></td>
                <td><span className="opx-skel" style={{ width: 60 }} /></td>
                <td><span className="opx-skel" style={{ width: 110 }} /></td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      {!loading && data && data.rows.length === 0 && (
        <div className="opx-state">
          <div className="opx-state-ico"><Icon name="search26" /></div>
          <h3>İşçi tapılmadı</h3>
          <p>{debounced ? 'Axtarışa uyğun işçi yoxdur.' : 'Bu siyahıda hələ işçi yoxdur.'}</p>
        </div>
      )}
      {failed && !loading && (
        <div className="opx-state error" style={{ paddingTop: 30, paddingBottom: 40 }}>
          <div className="opx-state-ico"><Icon name="warningRed26" /></div>
          <h3>İşçi siyahısı yüklənmədi</h3>
          <p>Bağlantını yoxlayın və yenidən cəhd edin.</p>
        </div>
      )}
      {data && data.total > pageSize && (
        <div className="opx-pager">
          <span>{fmtCount(data.total)} işçidən {(page - 1) * pageSize + 1}–{Math.min(data.total, page * pageSize)} göstərilir</span>
          <span className="grow" />
          <button type="button" className="opx-page" aria-label="Əvvəlki səhifə" disabled={page <= 1} onClick={() => setPage(page - 1)}><Icon name="pageLeft" /></button>
          <span className="opx-page cur" aria-current="page">{page}</span>
          <span style={{ padding: '0 4px' }}>/ {pages}</span>
          <button type="button" className="opx-page" aria-label="Növbəti səhifə" disabled={page >= pages} onClick={() => setPage(page + 1)}><Icon name="pageRight" /></button>
        </div>
      )}
    </div>
  )
}

function LocationsTab({ tenantId }: { tenantId: string }) {
  const [rows, setRows] = useState<TenantLocationRow[] | null>(null)
  const [failed, setFailed] = useState(false)

  useEffect(() => {
    let cancelled = false
    void getTenantLocations(tenantId).then(({ status, data }) => {
      if (cancelled) return
      if (status === 200 && Array.isArray(data)) setRows(data)
      else setFailed(true)
    })
    return () => { cancelled = true }
  }, [tenantId])

  return (
    <div className="opx-list">
      <div className="opx-table-scroll">
        <table className="opx-simple-table" style={{ minWidth: 760 }}>
          <thead>
            <tr><th style={{ paddingLeft: 22 }}>Filial</th><th className="num">İşçi sayı</th><th>Son skan</th><th>Giriş qaydası</th><th>Status</th></tr>
          </thead>
          <tbody>
            {rows?.map((l) => (
              <tr key={l.id}>
                <td style={{ paddingLeft: 22 }}>
                  <span style={{ fontWeight: 600 }}>{l.name}</span>
                  <span className="sub">{l.address ?? `${l.latitude.toFixed(4)}, ${l.longitude.toFixed(4)} · ${l.radiusMeters} m`}</span>
                </td>
                <td className="num" style={{ fontWeight: 500 }}>{fmtCount(l.employeeCount)}</td>
                <td className="muted">{l.lastScanDate ? fmtDate(l.lastScanDate) : <span className="opx-pill wait" style={{ minWidth: 0 }}>Hələ skan yoxdur</span>}</td>
                <td className="muted">{l.qrlessCheckIn ? 'QR-siz (selfi + GPS)' : 'QR poster'}</td>
                <td><StatusPill active={l.isActive} /></td>
              </tr>
            ))}
            {!rows && !failed && Array.from({ length: 4 }, (_, i) => (
              <tr key={i} aria-hidden="true">
                <td style={{ paddingLeft: 22 }}><span className="opx-skel" style={{ width: 200 }} /></td>
                <td><span className="opx-skel" style={{ width: 40, margin: '0 auto' }} /></td>
                <td><span className="opx-skel" style={{ width: 90 }} /></td>
                <td><span className="opx-skel" style={{ width: 110 }} /></td>
                <td><span className="opx-skel" style={{ width: 60 }} /></td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      {rows && rows.length === 0 && (
        <div className="opx-state">
          <div className="opx-state-ico"><Icon name="search26" /></div>
          <h3>Filial yoxdur</h3>
          <p>Filialı şirkətə daxil olub «Filiallar» bölməsindən əlavə edin.</p>
        </div>
      )}
      {failed && (
        <div className="opx-state error" style={{ paddingTop: 30, paddingBottom: 40 }}>
          <div className="opx-state-ico"><Icon name="warningRed26" /></div>
          <h3>Filiallar yüklənmədi</h3>
          <p>Bağlantını yoxlayın və yenidən cəhd edin.</p>
        </div>
      )}
    </div>
  )
}

function SettingsTab({ t, actions, onFeaturesChanged }: { t: SuperTenantDetail; actions: ReturnType<typeof useTenantDialogs>; onFeaturesChanged: () => Promise<void> }) {
  const ref: TenantRef = t
  const inviteState = !t.contactEmail
    ? 'Məsul şəxsin e-poçtu yoxdur'
    : t.inviteAccepted
      ? 'Qəbul edilib — məsul şəxs öz PIN-ini təyin edib'
      : t.inviteSentAtUtc
        ? `Göndərilib · ${fmtFullDateTime(t.inviteSentAtUtc)}`
        : 'Hələ e-poçtla göndərilməyib'

  return (
    <div className="opx-settings">
      <div className="opx-card opx-card-pad">
        <h2 className="opx-card-t">Şirkət profili</h2>
        <p className="opx-card-s">Rəsmi məlumatlar və məsul şəxs</p>
        <div className="opx-kv">
          <div><span>Şirkətin adı</span><span>{t.displayName}</span></div>
          <div><span>VÖEN</span><span>{t.taxId ?? '—'}</span></div>
          <div><span>Fəaliyyət sahəsi</span><span>{t.industry ?? '—'}</span></div>
          <div><span>Ünvan</span><span>{t.host}</span></div>
          <div><span>Məsul şəxs</span><span>{t.contactName ?? '—'}</span></div>
          <div><span>E-poçt</span><span>{t.contactEmail ?? '—'}</span></div>
          <div><span>Telefon</span><span>{fmtPhone(t.contactPhone) ?? '—'}</span></div>
        </div>
        {actions.canManage && (
          <div className="opx-card-actions">
            <button type="button" className="opx-btn" onClick={() => actions.open.edit(ref)}>Redaktə et</button>
          </div>
        )}
      </div>

      <div className="opx-card opx-card-pad">
        <h2 className="opx-card-t">Giriş və səlahiyyət</h2>
        <p className="opx-card-s">Şirkət administratorları və giriş dəvəti</p>
        <div className="opx-kv">
          <div><span>Dəvət</span><span>{inviteState}</span></div>
          <div>
            <span>Administratorlar</span>
            <span>
              {t.admins.length === 0 ? '—' : t.admins.map((a) => (
                <span key={a.id} style={{ display: 'block' }}>{a.name}{a.phone ? ` · ${fmtPhone(a.phone)}` : ''}</span>
              ))}
            </span>
          </div>
          <div><span>Admin hesabı</span><span>{t.hasAdmin ? 'Sahibi var' : 'Hələ heç kimə verilməyib'}</span></div>
        </div>
        {actions.canManage && (
          <div className="opx-card-actions">
            <button
              type="button"
              className="opx-btn primary"
              disabled={!t.isActive || !t.contactEmail || t.inviteAccepted === true || actions.busy === t.id}
              title={!t.isActive ? 'Şirkət passivdir' : !t.contactEmail ? 'Əvvəlcə məsul şəxsin e-poçtunu əlavə edin' : t.inviteAccepted ? 'Dəvət artıq qəbul edilib' : undefined}
              onClick={() => void actions.open.invite(ref)}
            >
              {t.inviteSentAtUtc ? 'Dəvəti yenidən göndər' : 'Dəvəti göndər'}
            </button>
            <button type="button" className="opx-btn" onClick={() => actions.open.admin(ref)}>{t.hasAdmin ? 'Admin əlavə et' : 'Admini təyin et'}</button>
          </div>
        )}
      </div>

      <div className="opx-card opx-card-pad">
        <h2 className="opx-card-t">Plan və limitlər</h2>
        <p className="opx-card-s">Kommersiya planı, limitlər və funksiyalar</p>
        <div className="opx-kv">
          <div><span>Plan</span><span>{t.plan ?? '—'}</span></div>
          <div><span>Maks. işçi</span><span>{t.maxEmployees ?? 'limitsiz'}</span></div>
          <div><span>Maks. filial</span><span>{t.maxLocations ?? 'limitsiz'}</span></div>
          <div><span>Aylıq qiymət</span><span>{t.monthlyPriceOverride != null ? formatMoney(t.monthlyPriceOverride) : t.plan === NON_PAYING_PLAN ? 'Hələ ödəniş etmir' : 'Pilləli tarif'}</span></div>
          <div><span>Demo</span><span>{t.trialEndsAtUtc ? `${fmtDate(t.trialEndsAtUtc.slice(0, 10))} tarixinədək` : '—'}</span></div>
          <div><span>Bağlı funksiyalar</span><span>{t.disabledFeatures.length === 0 ? 'Yoxdur' : t.disabledFeatures.join(', ')}</span></div>
        </div>
        {actions.canManage && (
          <div className="opx-card-actions">
            <button type="button" className="opx-btn" onClick={() => actions.open.plan(ref)}>Plan və limitləri dəyiş</button>
          </div>
        )}
      </div>

      <FeaturesCard t={t} canManage={actions.canManage} onChanged={onFeaturesChanged} />

      <div className={`opx-card opx-card-pad${t.isActive ? '' : ' opx-danger-zone'}`}>
        <h2 className="opx-card-t">Status və giriş</h2>
        <p className="opx-card-s">
          {t.isActive
            ? 'Şirkət aktivdir — işçilər giriş edə və skan edə bilər.'
            : 'Şirkət passivdir — ünvanı açılmır, heç kim girə bilmir, bütün məlumat olduğu kimi qalır.'}
        </p>
        <div className="opx-card-actions">
          {t.isActive && t.hasAdmin && <button type="button" className="opx-btn" onClick={() => void actions.open.view(ref)}>Bax (yalnız oxu)</button>}
          <button type="button" className="opx-btn" onClick={() => void actions.open.self(ref)}>Öz düzəlişləri ({t.selfCorrections.last90Days})</button>
          {actions.canManage && (t.isActive ? (
            <button type="button" className="opx-btn danger" onClick={() => actions.open.deactivate([ref])}>Passiv et</button>
          ) : (
            <>
              <button type="button" className="opx-btn primary" onClick={() => void actions.open.activate(ref)}>Aktiv et</button>
              <button type="button" className="opx-btn danger" onClick={() => void actions.open.remove(ref)}>Şirkəti sil</button>
            </>
          ))}
        </div>
      </div>

      <div className="opx-card opx-card-pad" style={{ gridColumn: '1 / -1' }}>
        <h2 className="opx-card-t">Son platforma əməliyyatları</h2>
        <p className="opx-card-s">Operatorların bu şirkət üzərində etdikləri — ən yenisi yuxarıda</p>
        {t.recentActions.length === 0 ? (
          <p className="opx-card-s" style={{ marginTop: 16 }}>Hələ qeyd yoxdur.</p>
        ) : (
          <div style={{ marginTop: 14, overflowX: 'auto' }}>
            <table className="opx-simple-table">
              <thead><tr><th>Vaxt</th><th>Kim</th><th>Əməliyyat</th><th>Detal</th></tr></thead>
              <tbody>
                {t.recentActions.map((a, i) => (
                  <tr key={i}>
                    <td className="muted" style={{ whiteSpace: 'nowrap' }}>{fmtFullDateTime(a.createdAtUtc)}</td>
                    <td>{a.actorName || '—'}</td>
                    <td>{AUDIT_LABELS[a.action] ?? a.action}</td>
                    <td className="muted">{a.details ?? ''}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </div>
    </div>
  )
}

/** «Bütün skanlara bax» — the company's latest check-ins. */
function ScansDialog({ tenant, onClose }: { tenant: SuperTenantDetail; onClose: () => void }) {
  const id = useDialogId()
  const [rows, setRows] = useState<TenantScanRow[] | null>(null)
  const [failed, setFailed] = useState(false)

  useEffect(() => {
    void getTenantScans(tenant.id, 200).then(({ status, data }) => {
      if (status === 200 && Array.isArray(data)) setRows(data)
      else setFailed(true)
    })
  }, [tenant.id])

  return (
    <Modal onClose={onClose} labelledBy={id} wide>
      <div className="opx-modal-ico blue"><Icon name="clockBlue" /></div>
      <h2 id={id}>«{tenant.displayName}» — son skanlar</h2>
      <p>Ən son 200 giriş, ən yenisi yuxarıda. Vaxtlar Bakı vaxtı ilədir.</p>
      <div className="opx-modal-body" style={{ maxHeight: 420, overflow: 'auto', border: '1px solid #e1e7f0', borderRadius: 8 }}>
        {failed ? (
          <div className="opx-pop-empty">Skanlar yüklənmədi.</div>
        ) : !rows ? (
          <div className="opx-pop-empty">Yüklənir…</div>
        ) : rows.length === 0 ? (
          <div className="opx-pop-empty">Hələ skan yoxdur.</div>
        ) : (
          <table className="opx-simple-table">
            <thead><tr><th>İşçi</th><th>Filial</th><th>Tarix</th><th>Giriş</th><th>Çıxış</th></tr></thead>
            <tbody>
              {rows.map((r) => (
                <tr key={r.id}>
                  <td style={{ fontWeight: 500 }}>{r.employeeName}</td>
                  <td className="muted">{r.locationName}</td>
                  <td className="muted" style={{ whiteSpace: 'nowrap' }}>{fmtDate(r.date)}</td>
                  <td style={{ fontVariantNumeric: 'tabular-nums' }}>{fmtTime(r.checkInAtUtc)}</td>
                  <td style={{ fontVariantNumeric: 'tabular-nums' }}>{fmtTime(r.checkOutAtUtc)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>
      <div className="opx-modal-foot">
        <button type="button" className="opx-btn primary" onClick={onClose}>Bağla</button>
      </div>
    </Modal>
  )
}
