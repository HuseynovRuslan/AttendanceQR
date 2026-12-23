import { useEffect, useState, type FormEvent } from 'react'
import {
  NON_PAYING_PLAN,
  bulkSetTenantActive,
  deleteTenant,
  getImpersonationTargets,
  getIndustries,
  getSuperFeatures,
  getSuperTenantSelfCorrections,
  getTenantDeletable,
  impersonateTenant,
  sendTenantInvite,
  setTenantActive,
  setTenantAdmin,
  setTenantPlan,
  setTenantProfile,
  viewTenant,
  type DeleteTenantResult,
  type ImpersonateResult,
  type ImpersonationTarget,
  type SendInviteResult,
  type SetTenantAdminResult,
  type SuperFeature,
  type SuperSelfCorrection,
  type TenantDeletable,
} from '../../../api/admin'
import { startImpersonation } from '../../../api/client'
import { useCan } from '../OperatorContext'
import { displayRoleName } from '../../../lib/roleNames'
import { formatMoney, moneyInputFilter, MONEY_MAX, parseMoney } from '../../../lib/money'
import { limitErrorText } from '../../../lib/limitErrors'
import { fmtDate } from '../../../lib/format'
import { Icon, Modal, useDialogId, fmtCount, type MenuItem } from '../ui'
import { errorText, handoverText, INVITE_REASON, LOGIN_URL, type TenantRef } from './shared'

/** EF entity names as the operator knows them, for the delete dialog's «what goes» list. */
const TABLE_NAMES: Record<string, string> = {
  Employee: 'işçi', Location: 'filial', Schedule: 'növbə', JobPosition: 'vəzifə', AuditLog: 'audit qeydi',
  Announcement: 'elan', NonWorkingDay: 'qeyri-iş günü', ManagedLocation: 'filial təyinatı',
  PushSubscription: 'bildiriş abunəsi', EmployeeNotification: 'bildiriş', DeviceBinding: 'cihaz',
  TaskItem: 'tapşırıq', TenantInvoice: 'hesab',
}

type Dialog =
  | { kind: 'impersonate'; tenant: TenantRef; targets: ImpersonationTarget[]; landing: string }
  | { kind: 'admin'; tenant: TenantRef }
  | { kind: 'adminIssued'; tenant: TenantRef; result: SetTenantAdminResult }
  | { kind: 'plan'; tenant: TenantRef }
  | { kind: 'self'; tenant: TenantRef; total: number; rows: SuperSelfCorrection[] }
  | { kind: 'delete'; info: TenantDeletable }
  | { kind: 'deleted'; name: string; result: DeleteTenantResult }
  | { kind: 'deactivate'; tenants: TenantRef[]; onDone?: (ids: string[]) => void }
  | { kind: 'invite'; tenant: TenantRef; result: SendInviteResult }
  | { kind: 'edit'; tenant: TenantRef }

/**
 * Every action the console takes on a company, with the dialog each one needs — shared by the list's «…»
 * menu and the details screen, so the two can never disagree about what «Passiv et» asks first.
 *
 * The actions themselves are the ones the console always had (borrow a seat, read-only view, name the admin,
 * plan and limits, self-corrections, switch off, delete) plus the redesign's (edit the profile, send the
 * login invitation); each still answers to the operator's role (useCan), and the server checks it again.
 */
export function useTenantDialogs({ onChanged, onDeleted }: { onChanged: () => void | Promise<void>; onDeleted?: () => void }) {
  const canManage = useCan('ManageTenants')
  const canImpersonate = useCan('Impersonate')
  const [dialog, setDialog] = useState<Dialog | null>(null)
  const [busy, setBusy] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)

  const close = () => setDialog(null)

  /** @param landing — the company screen the borrowed session opens on («İşçiləri əlavə edin» → employees). */
  async function impersonate(t: TenantRef, landing = '/admin') {
    if (!t.isActive) { setError(errorText({ error: 'TenantInactive' }, '')); return }
    setError(null)
    setBusy(t.id)
    const { status, data } = await getImpersonationTargets(t.id)
    setBusy(null)
    if (status === 200 && Array.isArray(data)) {
      if (data.length === 0) { setError('Daxil olmaq üçün uyğun hesab yoxdur'); return }
      setDialog({ kind: 'impersonate', tenant: t, targets: data, landing })
    } else {
      setError(errorText(data, 'Siyahı alınmadı'))
    }
  }

  async function view(t: TenantRef) {
    setError(null)
    setBusy(t.id)
    const { status, data } = await viewTenant(t.id)
    setBusy(null)
    if (status === 200 && data && !('error' in data)) {
      const r = data as ImpersonateResult
      startImpersonation(r.token, { tenantName: r.tenantName, adminName: r.adminName, readOnly: true })
      window.location.href = '/admin'
    } else {
      setError(errorText(data, 'Alınmadı'))
    }
  }

  async function selfCorrections(t: TenantRef) {
    setError(null)
    const r = await getSuperTenantSelfCorrections(t.id)
    if (r.status === 200 && r.data && 'selfCorrections' in r.data)
      setDialog({ kind: 'self', tenant: t, total: r.data.selfCorrections.last90Days, rows: r.data.selfCorrections.latest })
    else setError('Öz düzəlişləri yüklənmədi')
  }

  async function remove(t: TenantRef) {
    setError(null)
    setBusy(t.id)
    const { status, data } = await getTenantDeletable(t.id)
    setBusy(null)
    if (status === 200 && data && !('error' in data)) setDialog({ kind: 'delete', info: data as TenantDeletable })
    else setError('Yoxlanmadı')
  }

  async function activate(t: TenantRef) {
    setError(null)
    setBusy(t.id)
    const { status, data } = await setTenantActive(t.id, true)
    setBusy(null)
    if (status === 200) await onChanged()
    else setError(errorText(data, 'Dəyişmədi'))
  }

  async function invite(t: TenantRef) {
    setError(null)
    setBusy(t.id)
    const { status, data } = await sendTenantInvite(t.id)
    setBusy(null)
    if (status === 200 && data && !('error' in data)) {
      setDialog({ kind: 'invite', tenant: t, result: data as SendInviteResult })
      await onChanged()
    } else {
      setError(errorText(data, 'Dəvət hazırlanmadı'))
    }
  }

  function menuFor(t: TenantRef): MenuItem[] {
    return [
      {
        // The verb follows the job: this is how the operator gets inside to BUILD a company as much as how
        // they answer a support question about one.
        label: t.hasAdmin ? 'Şirkətə daxil ol' : 'Şirkəti qur',
        onClick: () => void impersonate(t),
        hidden: !t.isActive || !canImpersonate,
        disabled: busy === t.id,
      },
      // Read-only entry — every operator may read, and it is «Qrup rəhbəri»'s only way in.
      { label: 'Bax (yalnız oxu)', onClick: () => void view(t), hidden: !t.isActive || !t.hasAdmin },
      { label: 'Redaktə et', onClick: () => setDialog({ kind: 'edit', tenant: t }), hidden: !canManage },
      {
        label: 'Dəvəti göndər',
        onClick: () => void invite(t),
        hidden: !canManage || !t.isActive || !t.contactEmail,
        disabled: busy === t.id,
      },
      { label: t.hasAdmin ? 'Admin əlavə et' : 'Admini təyin et', onClick: () => setDialog({ kind: 'admin', tenant: t }), hidden: !canManage },
      { label: 'Plan və limitlər', onClick: () => setDialog({ kind: 'plan', tenant: t }), hidden: !canManage },
      { label: 'Öz düzəlişləri', onClick: () => void selfCorrections(t) },
      {
        label: t.isActive ? 'Passiv et' : 'Aktiv et',
        onClick: () => (t.isActive ? setDialog({ kind: 'deactivate', tenants: [t] }) : void activate(t)),
        danger: t.isActive,
        hidden: !canManage,
        disabled: busy === t.id,
      },
      {
        // Only for a company already switched off, so a live customer's menu has no delete in it at all.
        label: 'Şirkəti sil',
        onClick: () => void remove(t),
        danger: true,
        hidden: !canManage || t.isActive,
        disabled: busy === t.id,
        title: 'Yalnız heç vaxt skan olunmamış şirkət silinə bilər',
      },
    ]
  }

  const dialogs = dialog && (
    <>
      {dialog.kind === 'impersonate' && (
        <ImpersonateDialog tenant={dialog.tenant} targets={dialog.targets} landing={dialog.landing} onClose={close} />
      )}
      {dialog.kind === 'admin' && (
        <AdminDialog
          tenant={dialog.tenant}
          onClose={close}
          onIssued={async (result) => { setDialog({ kind: 'adminIssued', tenant: dialog.tenant, result }); await onChanged() }}
        />
      )}
      {dialog.kind === 'adminIssued' && <AdminIssuedDialog tenant={dialog.tenant} result={dialog.result} onClose={close} />}
      {dialog.kind === 'plan' && <PlanDialog tenant={dialog.tenant} onClose={close} onSaved={async () => { close(); await onChanged() }} />}
      {dialog.kind === 'self' && <SelfDialog tenant={dialog.tenant} total={dialog.total} rows={dialog.rows} onClose={close} />}
      {dialog.kind === 'delete' && (
        <DeleteDialog
          info={dialog.info}
          onClose={close}
          onDeleted={async (name, result) => { setDialog({ kind: 'deleted', name, result }); await onChanged() }}
        />
      )}
      {dialog.kind === 'deleted' && (
        <DeletedDialog name={dialog.name} result={dialog.result} onClose={() => { close(); onDeleted?.() }} />
      )}
      {dialog.kind === 'deactivate' && (
        <DeactivateDialog
          tenants={dialog.tenants}
          onClose={close}
          onDone={async (ids) => { close(); dialog.onDone?.(ids); await onChanged() }}
        />
      )}
      {dialog.kind === 'invite' && <InviteResultDialog tenant={dialog.tenant} result={dialog.result} onClose={close} />}
      {dialog.kind === 'edit' && <EditDialog tenant={dialog.tenant} onClose={close} onSaved={async () => { close(); await onChanged() }} />}
    </>
  )

  return {
    canManage,
    canImpersonate,
    busy,
    error,
    setError,
    menuFor,
    dialogs,
    open: {
      impersonate,
      view,
      invite,
      edit: (t: TenantRef) => setDialog({ kind: 'edit', tenant: t }),
      admin: (t: TenantRef) => setDialog({ kind: 'admin', tenant: t }),
      plan: (t: TenantRef) => setDialog({ kind: 'plan', tenant: t }),
      self: selfCorrections,
      remove,
      activate,
      deactivate: (tenants: TenantRef[], onDone?: (ids: string[]) => void) => setDialog({ kind: 'deactivate', tenants, onDone }),
    },
  }
}

// ── «N şirkəti passiv etmək istəyirsiniz?» — the design's dialog (7:2725) ─────────────────────────

function DeactivateDialog({ tenants, onClose, onDone }: {
  tenants: TenantRef[]
  onClose: () => void
  onDone: (ids: string[]) => void | Promise<void>
}) {
  const id = useDialogId()
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const people = tenants.reduce((s, t) => s + t.employeeCount, 0)
  const sites = tenants.reduce((s, t) => s + t.locationCount, 0)
  const n = tenants.length
  const single = n === 1

  async function confirm() {
    setSaving(true)
    setError(null)
    if (single) {
      const { status, data } = await setTenantActive(tenants[0].id, false)
      setSaving(false)
      if (status === 200) await onDone([tenants[0].id])
      else setError(errorText(data, 'Passiv edilmədi'))
      return
    }
    const { status, data } = await bulkSetTenantActive(tenants.map((t) => t.id), false)
    setSaving(false)
    if (status === 200 && data && 'updated' in data) {
      if (data.skipped.length > 0 && data.updated.length === 0) {
        setError(errorText({ error: data.skipped[0].error }, 'Passiv edilmədi'))
        return
      }
      await onDone(data.updated)
    } else {
      setError(errorText(data, 'Passiv edilmədi'))
    }
  }

  return (
    <Modal onClose={onClose} labelledBy={id}>
      <div className="opx-modal-ico"><Icon name="warningOrange24" /></div>
      <h2 id={id}>{single ? `«${tenants[0].displayName}» şirkətini passiv etmək istəyirsiniz?` : `${n} şirkəti passiv etmək istəyirsiniz?`}</h2>
      <p>
        {single ? 'Bu şirkətin' : 'Bu şirkətlərin'} istifadəçiləri platformaya giriş edə bilməyəcək. İşçi və filial
        məlumatları silinməyəcək.
      </p>
      <div className="opx-modal-list">
        {tenants.map((t) => (
          <div key={t.id}>
            <span>{t.displayName}</span>
            <span>{fmtCount(t.employeeCount)} işçi · {fmtCount(t.locationCount)} filial</span>
          </div>
        ))}
      </div>
      <div className="opx-modal-impact">Ümumi təsir: {fmtCount(people)} işçi · {fmtCount(sites)} filial</div>
      <div className="opx-modal-hint">{single ? 'Şirkəti' : 'Şirkətləri'} sonradan yenidən aktiv edə bilərsiniz.</div>
      {error && <div className="opx-modal-err">{error}</div>}
      <div className="opx-modal-foot">
        <button type="button" className="opx-btn" onClick={onClose}>Ləğv et</button>
        <button type="button" className="opx-btn danger" disabled={saving} onClick={() => void confirm()}>
          {saving ? 'Passiv edilir…' : single ? 'Şirkəti passiv et' : `${n} şirkəti passiv et`}
        </button>
      </div>
    </Modal>
  )
}

// ── «Şirkətə daxil ol» — whose seat to borrow ────────────────────────────────────────────────────

function ImpersonateDialog({ tenant, targets, landing, onClose }: {
  tenant: TenantRef
  targets: ImpersonationTarget[]
  landing: string
  onClose: () => void
}) {
  const id = useDialogId()
  const [chosen, setChosen] = useState<ImpersonationTarget | null>(targets.length === 1 ? targets[0] : null)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)

  async function go() {
    if (!chosen) return
    setSaving(true)
    setError(null)
    const { status, data } = await impersonateTenant(tenant.id, chosen.id)
    setSaving(false)
    if (status === 200 && data && !('error' in data)) {
      const r = data as ImpersonateResult
      startImpersonation(r.token, { tenantName: r.tenantName, adminName: r.adminName })
      // Both seats land inside /admin — the console reads the token's role and shows a manager the reduced
      // panel, which is exactly the screen a support call is about.
      window.location.href = landing
    } else {
      setError(errorText(data, 'Alınmadı'))
    }
  }

  return (
    <Modal onClose={onClose} labelledBy={id}>
      <div className="opx-modal-ico blue"><Icon name="arrowBlue" /></div>
      <h2 id={id}>«{tenant.displayName}» — kimin hesabı ilə daxil olursunuz?</h2>
      <p>
        60 dəqiqəlik sessiya. Hər addım audit olunur və şirkət də bunu öz jurnalında görür. Menecer seçsəniz onun
        gördüyü ekranı görəcəksiniz — filial məhdudiyyəti ilə birlikdə.
      </p>
      <div className="opx-modal-list" role="radiogroup" aria-label="Hesab">
        {targets.map((x) => (
          <div key={x.id}>
            <label style={{ display: 'flex', alignItems: 'center', gap: 10, cursor: 'pointer', minWidth: 0 }}>
              <input type="radio" name="seat" checked={chosen?.id === x.id} onChange={() => setChosen(x)} />
              <span style={{ fontSize: 14, fontWeight: 500, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>{x.fullName}</span>
            </label>
            <span>
              {displayRoleName(x.displayRole, x.role)}
              {x.role === 'Manager' && ` · ${x.branches.length > 0 ? x.branches.join(', ') : 'filial təyin edilməyib'}`}
            </span>
          </div>
        ))}
      </div>
      {error && <div className="opx-modal-err">{error}</div>}
      <div className="opx-modal-foot">
        <button type="button" className="opx-btn" onClick={onClose}>Ləğv et</button>
        <button type="button" className="opx-btn primary" disabled={!chosen || saving} onClick={() => void go()}>
          <Icon name="arrowWhite" />
          {saving ? 'Açılır…' : 'Şirkətə daxil ol'}
        </button>
      </div>
    </Modal>
  )
}

// ── «Admini təyin et» — the phone-based handover the console always had ──────────────────────────

function AdminDialog({ tenant, onClose, onIssued }: {
  tenant: TenantRef
  onClose: () => void
  onIssued: (r: SetTenantAdminResult) => void | Promise<void>
}) {
  const id = useDialogId()
  const [form, setForm] = useState({ fullName: tenant.contactName ?? '', phone: tenant.contactPhone ? `0${tenant.contactPhone}` : '', pin: '' })
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)

  async function submit(e: FormEvent) {
    e.preventDefault()
    setSaving(true)
    setError(null)
    const { status, data } = await setTenantAdmin(tenant.id, {
      phone: form.phone.trim(),
      fullName: form.fullName.trim() || undefined,
      pin: form.pin.trim() || undefined,
    })
    setSaving(false)
    if (status === 200 && data && !('error' in data)) await onIssued(data as SetTenantAdminResult)
    else setError(errorText(data, 'Təyin edilmədi'))
  }

  return (
    <Modal onClose={onClose} labelledBy={id}>
      <form onSubmit={submit}>
        <div className="opx-modal-ico blue"><Icon name="shieldBlue" /></div>
        <h2 id={id}>«{tenant.displayName}» — {tenant.hasAdmin ? 'admin əlavə et' : 'müştərinin adminini təyin et'}</h2>
        <p>
          {tenant.hasAdmin
            ? 'Bu şirkətin artıq admini var — bu, yanına ikinci admin əlavə edəcək.'
            : 'Şirkət qurularkən yaradılan admin hesabı bu şəxsə veriləcək. Telefon nömrəsi giriş adı olacaq.'}
        </p>
        <div className="opx-fields">
          <div className="opx-field">
            <label htmlFor={`${id}-n`}>Adı, soyadı</label>
            <input id={`${id}-n`} className="opx-input" value={form.fullName} placeholder="Ad və soyad"
              onChange={(e) => setForm((f) => ({ ...f, fullName: e.target.value }))} />
          </div>
          <div className="opx-field">
            <label htmlFor={`${id}-p`}>Telefon *</label>
            <input id={`${id}-p`} className="opx-input" type="tel" inputMode="tel" required value={form.phone} placeholder="0501234567"
              onChange={(e) => setForm((f) => ({ ...f, phone: e.target.value }))} />
          </div>
          <div className="opx-field">
            <label htmlFor={`${id}-pin`}>Müvəqqəti PIN</label>
            <input id={`${id}-pin`} className="opx-input" value={form.pin} placeholder="boş = avtomatik" maxLength={4} inputMode="numeric"
              onChange={(e) => setForm((f) => ({ ...f, pin: e.target.value.replace(/\D/g, '') }))} />
          </div>
        </div>
        {error && <div className="opx-modal-err">{error}</div>}
        <div className="opx-modal-foot">
          <button type="button" className="opx-btn" onClick={onClose}>Ləğv et</button>
          <button className="opx-btn primary" disabled={saving || !form.phone.trim()}>{saving ? 'Təyin edilir…' : 'Təyin et və PIN ver'}</button>
        </div>
      </form>
    </Modal>
  )
}

function CopyButton({ text, label = 'Məlumatları kopyala' }: { text: string; label?: string }) {
  const [copied, setCopied] = useState(false)
  return (
    <button
      type="button"
      className="opx-btn"
      onClick={() => {
        void navigator.clipboard?.writeText(text).then(() => {
          setCopied(true)
          setTimeout(() => setCopied(false), 1500)
        }).catch(() => {})
      }}
    >
      {copied ? '✓ Kopyalandı' : label}
    </button>
  )
}

function AdminIssuedDialog({ tenant, result, onClose }: { tenant: TenantRef; result: SetTenantAdminResult; onClose: () => void }) {
  const id = useDialogId()
  return (
    <Modal onClose={onClose} labelledBy={id}>
      <div className="opx-modal-ico green"><Icon name="checkGreen" /></div>
      <h2 id={id}>«{tenant.displayName}» müştəriyə hazırdır</h2>
      <p>PIN yalnız indi görünür. Admin ilk girişdə öz PIN-ini təyin edəcək — şəkil istənməyəcək.</p>
      <div className="opx-handover">
        <dl>
          <dt>Admin</dt><dd>{result.fullName}</dd>
          <dt>Giriş</dt><dd>{LOGIN_URL}</dd>
          <dt>Telefon</dt><dd>0{result.phone}</dd>
          <dt>Müvəqqəti PIN</dt><dd className="pin">{result.tempPin}</dd>
        </dl>
      </div>
      <div className="opx-modal-foot">
        <CopyButton text={handoverText(LOGIN_URL, `0${result.phone}`, result.tempPin)} />
        <button type="button" className="opx-btn primary" onClick={onClose}>Bağla</button>
      </div>
    </Modal>
  )
}

// ── «Dəvəti göndər» — the result ─────────────────────────────────────────────────────────────────

function InviteResultDialog({ tenant, result, onClose }: { tenant: TenantRef; result: SendInviteResult; onClose: () => void }) {
  const id = useDialogId()
  return (
    <Modal onClose={onClose} labelledBy={id}>
      <div className={`opx-modal-ico ${result.inviteSent ? 'green' : ''}`}>
        <Icon name={result.inviteSent ? 'checkGreen' : 'warningOrange24'} />
      </div>
      <h2 id={id}>{result.inviteSent ? 'Dəvət göndərildi' : 'Dəvət hazırdır — özünüz çatdırın'}</h2>
      <p>
        {result.inviteSent
          ? <>Giriş dəvəti <b>{result.email}</b> ünvanına göndərildi. Əvvəlki müvəqqəti PIN artıq işləmir.</>
          : <>{INVITE_REASON[result.inviteError ?? ''] ?? 'E-poçt göndərilmədi.'} Aşağıdakı məlumatları «{tenant.displayName}» şirkətinin məsul şəxsinə çatdırın.</>}
      </p>
      {!result.inviteSent && (
        <div className="opx-handover">
          <dl>
            <dt>Giriş</dt><dd>{LOGIN_URL}</dd>
            <dt>Giriş adı</dt><dd>{result.email}</dd>
            <dt>Müvəqqəti PIN</dt><dd className="pin">{result.tempPin}</dd>
          </dl>
          PIN yalnız indi görünür. İlk girişdə məsul şəxs öz PIN-ini təyin edəcək.
        </div>
      )}
      <div className="opx-modal-foot">
        {!result.inviteSent && <CopyButton text={handoverText(LOGIN_URL, result.email, result.tempPin)} />}
        <button type="button" className="opx-btn primary" onClick={onClose}>Bağla</button>
      </div>
    </Modal>
  )
}

// ── «Plan və limitlər» ───────────────────────────────────────────────────────────────────────────

function PlanDialog({ tenant, onClose, onSaved }: { tenant: TenantRef; onClose: () => void; onSaved: () => void | Promise<void> }) {
  const id = useDialogId()
  const [features, setFeatures] = useState<SuperFeature[]>([])
  const [form, setForm] = useState({
    plan: tenant.plan ?? '',
    maxEmployees: tenant.maxEmployees != null ? String(tenant.maxEmployees) : '',
    maxLocations: tenant.maxLocations != null ? String(tenant.maxLocations) : '',
    priceOverride: tenant.monthlyPriceOverride != null ? String(tenant.monthlyPriceOverride) : '',
    // Seeded from the company so saving the form cannot quietly clear a demo — see TenantPlanInput.
    trialEnds: tenant.trialEndsAtUtc ? tenant.trialEndsAtUtc.slice(0, 10) : '',
    disabled: [...tenant.disabledFeatures],
  })
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)

  useEffect(() => {
    void getSuperFeatures().then(({ status, data }) => { if (status === 200 && Array.isArray(data)) setFeatures(data) })
  }, [])

  async function save() {
    // An empty price clears the override on purpose; a malformed one must be said, never become NaN → null.
    const raw = form.priceOverride.trim()
    let override: number | null = null
    if (raw) {
      const n = parseMoney(raw)
      if (n === null) { setError(`Fərdi qiymət yanlışdır (məs. 1250 və ya 1250.50, ən çox ${formatMoney(MONEY_MAX)})`); return }
      override = n
    }
    setSaving(true)
    setError(null)
    const { status, data } = await setTenantPlan(tenant.id, {
      plan: form.plan || null,
      maxEmployees: form.maxEmployees ? Number(form.maxEmployees) : null,
      maxLocations: form.maxLocations ? Number(form.maxLocations) : null,
      monthlyPriceOverride: override,
      trialEndsAtUtc: form.trialEnds || null,
      disabledFeatures: form.disabled,
    })
    setSaving(false)
    if (status === 200) await onSaved()
    else setError(limitErrorText(data, { monthlyPriceOverride: 'Fərdi qiymət' }) ?? errorText(data, 'Plan yadda saxlanmadı'))
  }

  const price = form.priceOverride.trim()

  return (
    <Modal onClose={onClose} labelledBy={id} wide>
      <h2 id={id}>«{tenant.displayName}» — plan və funksiyalar</h2>
      <div className="opx-fields">
        <div className="opx-field">
          <label htmlFor={`${id}-plan`}>Plan</label>
          <div className="opx-input-wrap">
            <select id={`${id}-plan`} className="opx-input" value={form.plan} onChange={(e) => {
              const plan = e.target.value
              // Not paying yet: there is no price to negotiate, and one left behind would bill the company.
              setForm((f) => ({ ...f, plan, priceOverride: plan === NON_PAYING_PLAN ? '' : f.priceOverride }))
            }}>
              {/* The plan prices the company (Pricing.Packages) — the same list as the picker on «Ödənişlər». */}
              <option value="">— avtomatik (işçi sayına görə)</option>
              <option value="Start">Start — 4 ₼/işçi</option>
              <option value="Biznes">Biznes — 3.5 ₼/işçi</option>
              <option value="Korporativ">Korporativ — 3 ₼/işçi</option>
              <option value="Enterprise">Enterprise — 3 ₼/işçi</option>
              <option value="Xüsusi">Xüsusi — 0.99 ₼/işçi, filial pulsuz</option>
              <option value={NON_PAYING_PLAN}>Hələ ödəniş etmir — cəmə daxil deyil</option>
            </select>
            <Icon name="chevronDown" />
          </div>
        </div>
        <div className="opx-field">
          <label htmlFor={`${id}-trial`}>Demo bitmə tarixi</label>
          <input id={`${id}-trial`} type="date" className="opx-input" value={form.trialEnds}
            onChange={(e) => setForm((f) => ({ ...f, trialEnds: e.target.value }))} />
        </div>
        <div className="opx-field">
          <label htmlFor={`${id}-me`}>Maks. işçi</label>
          <input id={`${id}-me`} className="opx-input" inputMode="numeric" placeholder="limitsiz" value={form.maxEmployees}
            onChange={(e) => setForm((f) => ({ ...f, maxEmployees: e.target.value.replace(/\D/g, '') }))} />
        </div>
        <div className="opx-field">
          <label htmlFor={`${id}-ml`}>Maks. filial</label>
          <input id={`${id}-ml`} className="opx-input" inputMode="numeric" placeholder="limitsiz" value={form.maxLocations}
            onChange={(e) => setForm((f) => ({ ...f, maxLocations: e.target.value.replace(/\D/g, '') }))} />
        </div>
        <div className="opx-field full">
          <label htmlFor={`${id}-price`}>Fərdi aylıq qiymət (₼)</label>
          <input id={`${id}-price`} className="opx-input" placeholder={form.plan === NON_PAYING_PLAN ? 'hələ ödəniş etmir' : 'boş = paketin tarifi'} value={form.priceOverride}
            disabled={form.plan === NON_PAYING_PLAN}
            onChange={(e) => setForm((f) => ({ ...f, priceOverride: moneyInputFilter(e.target.value) }))} />
          <div className="hint">
            {price
              ? (parseMoney(price) !== null ? <>= <b>{formatMoney(parseMoney(price)!)}</b> / ay</> : <span style={{ color: '#b93838' }}>Qiymət yanlışdır — məs. 1250 və ya 1250.50</span>)
              : 'Böyük/razılaşdırılmış hesablar üçün. Boş buraxsanız qiymət paketdən (paket yoxdursa, işçi sayından) hesablanır. Demo tarixi keçəndə heç nə söndürülmür.'}
          </div>
        </div>
        <div className="opx-field full">
          <span className="lbl">Funksiyalar (işarəli = aktiv)</span>
          <div style={{ display: 'flex', flexWrap: 'wrap', gap: 18 }}>
            {features.map((f) => (
              <label key={f.key} style={{ display: 'flex', alignItems: 'center', gap: 8, fontSize: 14, cursor: 'pointer' }}>
                <input
                  type="checkbox"
                  checked={!form.disabled.includes(f.key)}
                  onChange={() => setForm((s) => ({
                    ...s,
                    disabled: s.disabled.includes(f.key) ? s.disabled.filter((k) => k !== f.key) : [...s.disabled, f.key],
                  }))}
                />
                {f.label}
              </label>
            ))}
          </div>
        </div>
      </div>
      {error && <div className="opx-modal-err">{error}</div>}
      <div className="opx-modal-foot">
        <button type="button" className="opx-btn" onClick={onClose}>Ləğv et</button>
        <button type="button" className="opx-btn primary" disabled={saving} onClick={() => void save()}>{saving ? 'Yadda saxlanır…' : 'Yadda saxla'}</button>
      </div>
    </Modal>
  )
}

// ── «Öz düzəlişləri» — read-only ─────────────────────────────────────────────────────────────────

function SelfDialog({ tenant, total, rows, onClose }: { tenant: TenantRef; total: number; rows: SuperSelfCorrection[]; onClose: () => void }) {
  const id = useDialogId()
  return (
    <Modal onClose={onClose} labelledBy={id} wide>
      <h2 id={id}>«{tenant.displayName}» — öz düzəlişləri</h2>
      <p>
        Son 90 gün: {total}. İşçinin öz gününə etdiyi düzəlişlər — yalnız şirkətdə başqa düzəliş edən olmayanda
        mümkündür. Yalnız oxumaq üçün.
      </p>
      <div className="opx-modal-body" style={{ maxHeight: 380, overflow: 'auto', border: '1px solid #e1e7f0', borderRadius: 8 }}>
        {rows.length === 0 ? (
          <div className="opx-pop-empty">Yoxdur.</div>
        ) : (
          <table className="opx-simple-table">
            <thead><tr><th>Gün</th><th>İşçi</th><th>Nə</th><th>Əvvəl → sonra (UTC)</th><th>Səbəb</th><th>Vəziyyət</th></tr></thead>
            <tbody>
              {rows.map((r, i) => (
                <tr key={i}>
                  <td>{fmtDate(r.date)}</td>
                  <td>{r.employeeName}</td>
                  <td>{r.kind}</td>
                  <td className="muted">
                    {(r.checkInBeforeUtc ?? '—').slice(11, 16)}–{(r.checkOutBeforeUtc ?? '—').slice(11, 16)} → {(r.checkInAfterUtc ?? '—').slice(11, 16)}–{(r.checkOutAfterUtc ?? '—').slice(11, 16)}
                  </td>
                  <td style={{ maxWidth: 240 }}>{r.reason}</td>
                  <td>{r.awaitsApproval ? 'Təsdiq gözləyir' : 'Tətbiq olunub'}</td>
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

// ── «Şirkəti sil» — the numbers are the safeguard ────────────────────────────────────────────────

function DeleteDialog({ info, onClose, onDeleted }: {
  info: TenantDeletable
  onClose: () => void
  onDeleted: (name: string, r: DeleteTenantResult) => void | Promise<void>
}) {
  const id = useDialogId()
  const [typed, setTyped] = useState('')
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)

  async function confirm() {
    setSaving(true)
    setError(null)
    const { status, data } = await deleteTenant(info.id, typed.trim())
    setSaving(false)
    if (status === 200 && data && !('error' in data)) await onDeleted(info.displayName, data as DeleteTenantResult)
    else setError(errorText(data, 'Silinmədi'))
  }

  return (
    <Modal onClose={onClose} labelledBy={id}>
      <div className="opx-modal-ico"><Icon name="warningOrange24" /></div>
      <h2 id={id}>«{info.displayName}» silinsin?</h2>
      {!info.canDelete ? (
        <>
          <p>
            {info.reason === 'TenantIsActive' && <>Bu şirkət <b>aktivdir</b>. Silmək üçün əvvəlcə passiv edin — bu geri qaytarıla bilər.</>}
            {info.reason === 'TenantHasHistory' && (
              <>Bu şirkətdə <b>davamiyyət tarixçəsi var</b> — {info.usage.records} skan, {info.usage.summaries} günlük yekun,
                {' '}{info.usage.visits} sahə ziyarəti. Bir skan kiminsə bir günlük maaşıdır, ona görə belə şirkət silinmir. Passiv
                halda qalsın: heç kim girə bilməyəcək, məlumat isə olduğu kimi qalacaq.</>
            )}
            {info.reason === 'TenantHasInvoices' && <>Bu şirkətə <b>{info.usage.invoices} hesab</b> kəsilib — yəni müştərisidir. Hesab tarixçəsi silinməməlidir.</>}
            {info.reason === 'TenantHasOperator' && <>Bu şirkətin içində <b>operator hesabı</b> var — silinsə, öz girişinizi itirərsiniz.</>}
          </p>
          <div className="opx-modal-foot">
            <button type="button" className="opx-btn primary" onClick={onClose}>Bağla</button>
          </div>
        </>
      ) : (
        <>
          <p>Bu şirkətdə heç kim heç vaxt skan etməyib, ona görə silinə bilər. Həmişəlik gedəcək:</p>
          <div className="opx-modal-list">
            {Object.keys(info.rows).length === 0
              ? <div><span>boş şirkət — silinəcək sətir yoxdur</span><span /></div>
              : Object.entries(info.rows).map(([table, n]) => (
                <div key={table}><span>{TABLE_NAMES[table] ?? table}</span><span>{n}</span></div>
              ))}
          </div>
          <div className="opx-modal-hint">Geri qaytarmaq olmur. Baza gecə ehtiyat nüsxəsindən bərpa oluna bilər, şəkillər isə yox.</div>
          <div className="opx-field" style={{ marginTop: 16 }}>
            <label htmlFor={`${id}-c`}>Təsdiq üçün şirkətin adını yazın</label>
            <input id={`${id}-c`} className="opx-input" value={typed} placeholder={info.displayName} onChange={(e) => setTyped(e.target.value)} />
          </div>
          {error && <div className="opx-modal-err">{error}</div>}
          <div className="opx-modal-foot">
            <button type="button" className="opx-btn" onClick={onClose}>Ləğv et</button>
            <button type="button" className="opx-btn danger" disabled={saving || typed.trim() !== info.displayName} onClick={() => void confirm()}>
              {saving ? 'Silinir…' : 'Həmişəlik sil'}
            </button>
          </div>
        </>
      )}
    </Modal>
  )
}

function DeletedDialog({ name, result, onClose }: { name: string; result: DeleteTenantResult; onClose: () => void }) {
  const id = useDialogId()
  return (
    <Modal onClose={onClose} labelledBy={id}>
      <div className="opx-modal-ico green"><Icon name="checkGreen" /></div>
      <h2 id={id}>«{name}» silindi</h2>
      <p>{result.rowsDeleted} sətir, {result.photosDeleted} şəkil silindi.</p>
      {result.photosPending > 0 && (
        <div className="opx-modal-err">
          Diqqət: {result.photosPending} şəkil anbardan silinmədi. Şirkət getdi, şəkillər qaldı — server loglarına baxın.
        </div>
      )}
      <div className="opx-modal-foot">
        <button type="button" className="opx-btn primary" onClick={onClose}>Bağla</button>
      </div>
    </Modal>
  )
}

// ── «Redaktə et» — the company's name and profile ────────────────────────────────────────────────

function EditDialog({ tenant, onClose, onSaved }: { tenant: TenantRef; onClose: () => void; onSaved: () => void | Promise<void> }) {
  const id = useDialogId()
  const [industries, setIndustries] = useState<string[]>([])
  const [form, setForm] = useState({
    displayName: tenant.displayName,
    taxId: tenant.taxId ?? '',
    industry: tenant.industry ?? '',
    contactName: tenant.contactName ?? '',
    contactEmail: tenant.contactEmail ?? '',
    contactPhone: tenant.contactPhone ? `0${tenant.contactPhone}` : '',
  })
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)

  useEffect(() => {
    void getIndustries().then(({ status, data }) => { if (status === 200 && Array.isArray(data)) setIndustries(data) })
  }, [])

  const set = (k: keyof typeof form) => (v: string) => setForm((f) => ({ ...f, [k]: v }))

  async function submit(e: FormEvent) {
    e.preventDefault()
    setSaving(true)
    setError(null)
    const { status, data } = await setTenantProfile(tenant.id, {
      displayName: form.displayName.trim(),
      taxId: form.taxId.trim() || null,
      industry: form.industry || null,
      contactName: form.contactName.trim() || null,
      contactEmail: form.contactEmail.trim() || null,
      contactPhone: form.contactPhone.trim() || null,
    })
    setSaving(false)
    if (status === 200) await onSaved()
    else setError(limitErrorText(data, { displayName: 'Şirkətin adı', contactName: 'Məsul şəxs', contactEmail: 'E-poçt' }) ?? errorText(data, 'Yadda saxlanmadı'))
  }

  return (
    <Modal onClose={onClose} labelledBy={id} wide>
      <form onSubmit={submit}>
        <h2 id={id}>Şirkəti redaktə et</h2>
        <p>Şirkətin adı və profili. Məsul şəxsin məlumatları girişə toxunmur — dəvəti «Dəvəti göndər» göndərir.</p>
        <div className="opx-fields">
          <div className="opx-field full">
            <label htmlFor={`${id}-name`}>Şirkətin adı *</label>
            <input id={`${id}-name`} className="opx-input" required value={form.displayName} onChange={(e) => set('displayName')(e.target.value)} />
          </div>
          <div className="opx-field">
            <label htmlFor={`${id}-tax`}>VÖEN</label>
            <input id={`${id}-tax`} className="opx-input" inputMode="numeric" maxLength={10} placeholder="10 rəqəmli VÖEN" value={form.taxId}
              onChange={(e) => set('taxId')(e.target.value.replace(/\D/g, ''))} />
          </div>
          <div className="opx-field">
            <label htmlFor={`${id}-ind`}>Fəaliyyət sahəsi</label>
            <div className="opx-input-wrap">
              <select id={`${id}-ind`} className={`opx-input${form.industry ? '' : ' placeholder'}`} value={form.industry} onChange={(e) => set('industry')(e.target.value)}>
                <option value="">Sahə seçin</option>
                {industries.map((i) => <option key={i} value={i}>{i}</option>)}
                {form.industry && !industries.includes(form.industry) && <option value={form.industry}>{form.industry}</option>}
              </select>
              <Icon name="chevronDown" />
            </div>
          </div>
          <div className="opx-field">
            <label htmlFor={`${id}-cn`}>Məsul şəxsin adı</label>
            <input id={`${id}-cn`} className="opx-input" placeholder="Ad və soyad" value={form.contactName} onChange={(e) => set('contactName')(e.target.value)} />
          </div>
          <div className="opx-field">
            <label htmlFor={`${id}-ce`}>E-poçt ünvanı</label>
            <input id={`${id}-ce`} className="opx-input" type="email" placeholder="admin@sirket.az" value={form.contactEmail} onChange={(e) => set('contactEmail')(e.target.value)} />
          </div>
          <div className="opx-field">
            <label htmlFor={`${id}-cp`}>Telefon nömrəsi</label>
            <input id={`${id}-cp`} className="opx-input" type="tel" inputMode="tel" placeholder="+994 __ ___ __ __" value={form.contactPhone} onChange={(e) => set('contactPhone')(e.target.value)} />
          </div>
        </div>
        {error && <div className="opx-modal-err">{error}</div>}
        <div className="opx-modal-foot">
          <button type="button" className="opx-btn" onClick={onClose}>Ləğv et</button>
          <button className="opx-btn primary" disabled={saving || !form.displayName.trim()}>{saving ? 'Yadda saxlanır…' : 'Yadda saxla'}</button>
        </div>
      </form>
    </Modal>
  )
}
