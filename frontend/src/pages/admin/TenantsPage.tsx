import { useEffect, useState, type FormEvent } from 'react'
import {
  getSuperAudit,
  searchSuperUsers,
  resetSuperUserPin,
  reactivateSuperUser,
  revokeSuperUserSessions,
  type SuperAuditEntry,
  type SuperUser,
} from '../../api/admin'
import { COMPANY_TZ } from '../../lib/format'
import { useCan } from '../operator/OperatorContext'
import { IconCheck } from '../../components/icons'

/*
 * The operator console's «İstifadəçilər» and «Audit» screens. They were two of the four tabs of the old
 * platform page; the companies tab moved to pages/operator/tenants (the redesigned list, details and form),
 * and the overview tab became the group board.
 */

// Stable action codes → readable Azerbaijani labels for the audit trail.
const AUDIT_LABELS: Record<string, string> = {
  TenantCreated: 'Şirkət yaradıldı',
  TenantEnabled: 'Şirkət aktiv edildi',
  TenantDisabled: 'Şirkət passiv edildi',
  TenantBrandingChanged: 'Brendinq dəyişdi',
  TenantPlanChanged: 'Plan dəyişdi',
  TenantFeatureChanged: 'Funksiya dəyişdi',
  TenantProfileChanged: 'Profil dəyişdi',
  TenantInviteSent: 'Giriş dəvəti göndərildi',
  TenantInviteIssued: 'Giriş dəvəti hazırlandı',
  TenantAdminCreated: 'Admin əlavə edildi',
  TenantAdminClaimed: 'Admin təyin edildi',
  TenantDeleted: 'Şirkət silindi',
  ImpersonationStarted: 'Dəstək sessiyası',
  ViewStarted: 'Baxış sessiyası',
  GlobalAnnouncementPosted: 'Qlobal elan',
  GlobalAnnouncementRetired: 'Elan dayandırıldı',
  OperatorRoleChanged: 'Operator rolu dəyişdi',
}

function fmtDateTime(iso: string) {
  // The operator may well be reading this from anywhere; the companies are all in Baku, and so are
  // the events being listed.
  return new Date(iso).toLocaleString('az-AZ', {
    day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit',
    timeZone: COMPANY_TZ,
  })
}
// ── İstifadəçilər: find anyone on the platform and help them back in ─────────
export function SuperUsers({ initialQuery = '' }: { initialQuery?: string } = {}) {
  const canUsers = useCan('ManageUsers')
  const [q, setQ] = useState(initialQuery)
  const [rows, setRows] = useState<SuperUser[]>([])
  const [loading, setLoading] = useState(false)
  const [searched, setSearched] = useState(false)
  const [busyId, setBusyId] = useState<string | null>(null)
  const [pin, setPin] = useState<{ id: string; tempPin: string } | null>(null)
  const [msg, setMsg] = useState<string | null>(null)

  /**
   * `keepResult` is the refresh after an action. It must not wipe what that action just showed: the reset PIN is
   * shown once and lives only in this state, and the refresh used to clear it the moment it appeared. The operator
   * saw «reset» succeed with no PIN on the screen, reset again, and got the same blank (2026-11-11).
   */
  async function search(e?: FormEvent, keepResult = false) {
    e?.preventDefault()
    if (q.trim().length < 2) return
    setLoading(true); setSearched(true)
    if (!keepResult) { setPin(null); setMsg(null) }
    const { status, data } = await searchSuperUsers(q.trim())
    setLoading(false)
    setRows(status === 200 && Array.isArray(data) ? data : [])
  }

  // Opened from the console's global search with a name already chosen: show that person at once.
  useEffect(() => {
    if (initialQuery.trim().length >= 2) void search()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  async function act(u: SuperUser, kind: 'pin' | 'reactivate' | 'revoke') {
    const ask = { pin: 'PIN sıfırlansın?', reactivate: 'Hesab aktiv edilsin?', revoke: 'Bütün sessiyalar bağlansın?' }
    if (!window.confirm(`"${u.fullName}" — ${ask[kind]}`)) return
    setBusyId(u.id); setPin(null); setMsg(null)
    const res =
      kind === 'pin' ? await resetSuperUserPin(u.id) :
      kind === 'reactivate' ? await reactivateSuperUser(u.id) :
      await revokeSuperUserSessions(u.id)
    setBusyId(null)
    if (res.status === 200 && res.data && !('error' in res.data)) {
      if (kind === 'pin' && 'tempPin' in res.data) setPin({ id: u.id, tempPin: (res.data as { tempPin: string }).tempPin })
      else setMsg(kind === 'reactivate' ? 'Hesab aktiv edildi ✓' : 'Sessiyalar bağlandı ✓')
      await search(undefined, true)
    } else {
      setMsg('Alınmadı')
    }
  }

  return (
    <div>
      <form onSubmit={search} style={{ display: 'flex', gap: 8, marginBottom: 12 }}>
        <input className="inp" value={q} onChange={(e) => setQ(e.target.value)} placeholder="Ad, telefon və ya email…" style={{ maxWidth: 360 }} />
        <button className="btn btn-primary" disabled={q.trim().length < 2}>Axtar</button>
      </form>

      {msg && (
        <div className="card card-pad" style={{ marginBottom: 12, borderColor: 'var(--leaf)', display: 'flex', gap: 8, alignItems: 'center' }}>
          <IconCheck /><span style={{ fontSize: 13 }}>{msg}</span>
        </div>
      )}
      {pin && (
        <div className="card card-pad" style={{ marginBottom: 12, borderColor: 'var(--leaf)' }}>
          <div className="card-title" style={{ display: 'flex', alignItems: 'center', gap: 8 }}><IconCheck /> Yeni müvəqqəti PIN</div>
          <div style={{ fontSize: 13 }}>PIN: <b style={{ fontFamily: "'IBM Plex Mono',monospace", fontSize: 18 }}>{pin.tempPin}</b></div>
          <div className="muted" style={{ fontSize: 12, marginTop: 6 }}>
            Yalnız indi görünür. İşçiyə çatdırın — ilk girişdə öz PIN-ini təyin edəcək. Köhnə sessiyalar bağlandı.
          </div>
        </div>
      )}

      <div className="card">
        <table className="tbl">
          <thead>
            <tr><th>İşçi</th><th>Şirkət</th><th>Telefon</th><th>Rol</th><th>Status</th><th /></tr>
          </thead>
          <tbody>
            {loading && <tr><td colSpan={6} className="muted" style={{ padding: 18 }}>Axtarılır…</td></tr>}
            {!loading && !searched && (
              <tr><td colSpan={6} className="muted" style={{ padding: 18 }}>Ad, telefon və ya email yazın (ən azı 2 simvol) və axtarın.</td></tr>
            )}
            {!loading && searched && rows.length === 0 && (
              <tr><td colSpan={6} className="muted" style={{ padding: 18 }}>Tapılmadı</td></tr>
            )}
            {rows.map((u) => (
              <tr key={u.id} style={{ opacity: u.isActive ? 1 : 0.55 }}>
                <td>
                  <div style={{ fontWeight: 700 }}>{u.fullName}</div>
                  {u.email && <div style={{ fontSize: 11, color: 'var(--c400)' }}>{u.email}</div>}
                </td>
                <td style={{ fontSize: 13 }}>{u.tenantName ?? u.tenantSlug ?? '—'}</td>
                <td style={{ fontSize: 13 }}>{u.phone ? `0${u.phone}` : '—'}</td>
                <td style={{ fontSize: 13 }}>{u.role}</td>
                <td>
                  {u.isActive
                    ? <span className="tag" style={{ background: 'var(--leaf-bg)', color: 'var(--leaf-d)' }}>Aktiv</span>
                    : <span className="tag" style={{ background: 'rgba(154,52,18,0.12)', color: '#9a3412' }}>Söndürülüb</span>}
                </td>
                <td style={{ textAlign: 'right', whiteSpace: 'nowrap' }}>
                  {canUsers ? (
                    <>
                      <button className="btn btn-sm" disabled={busyId === u.id} onClick={() => void act(u, 'pin')}>PIN sıfırla</button>{' '}
                      {!u.isActive && (
                        <button className="btn btn-sm" disabled={busyId === u.id} onClick={() => void act(u, 'reactivate')}>Aktiv et</button>
                      )}{' '}
                      <button className="btn btn-sm" disabled={busyId === u.id} onClick={() => void act(u, 'revoke')}>Sessiyaları bağla</button>
                    </>
                  ) : (
                    <span className="muted" style={{ fontSize: 12 }}>—</span>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </div>
  )
}

// ── Audit: the platform action trail ────────────────────────────────────────
export function SuperAudit() {
  const [rows, setRows] = useState<SuperAuditEntry[]>([])
  const [loading, setLoading] = useState(true)

  useEffect(() => {
    void (async () => {
      const { status, data } = await getSuperAudit(200)
      setLoading(false)
      if (status === 200 && Array.isArray(data)) setRows(data)
    })()
  }, [])

  return (
    <div className="card">
      <table className="tbl">
        <thead>
          <tr>
            <th>Vaxt</th>
            <th>Kim</th>
            <th>Əməliyyat</th>
            <th>Şirkət</th>
            <th>Detal</th>
          </tr>
        </thead>
        <tbody>
          {loading && <tr><td colSpan={5} className="muted" style={{ padding: 18 }}>Yüklənir…</td></tr>}
          {!loading && rows.length === 0 && <tr><td colSpan={5} className="muted" style={{ padding: 18 }}>Hələ qeyd yoxdur</td></tr>}
          {rows.map((a) => (
            <tr key={a.id}>
              <td style={{ fontSize: 12, whiteSpace: 'nowrap' }}>{fmtDateTime(a.createdAtUtc)}</td>
              <td style={{ fontSize: 13, fontWeight: 600 }}>{a.actorName || '—'}</td>
              <td><span className="tag">{AUDIT_LABELS[a.action] ?? a.action}</span></td>
              <td style={{ fontSize: 13 }}>{a.targetTenantSlug ?? '—'}</td>
              <td style={{ fontSize: 12, color: 'var(--c400)' }}>{a.details ?? ''}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  )
}
