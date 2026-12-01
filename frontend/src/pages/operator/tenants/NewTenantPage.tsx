import { useEffect, useRef, useState, type FormEvent } from 'react'
import { Link, useNavigate } from 'react-router-dom'
import { createTenant, getIndustries, type CreateTenantInput, type CreateTenantResult } from '../../../api/admin'
import { slugify, withSuffix } from '../../../lib/tenantSlug'
import { useCan } from '../OperatorContext'
import { Icon } from '../ui'
import { useTenantDialogs } from './TenantDialogs'
import { announceTenantsChanged, errorCodeOf, errorText, handoverText, INVITE_REASON, LOGIN_URL, type TenantRef } from './shared'

type Field = 'displayName' | 'taxId' | 'contactName' | 'contactEmail' | 'contactPhone'

/** Each field's message under it, and its phrase in the summary sentence above the form. */
const PROBLEMS: Record<string, { under: string; phrase: string }> = {
  displayNameMissing: { under: 'Şirkətin adını daxil edin.', phrase: 'şirkətin adını daxil edin' },
  taxIdBad: { under: 'VÖEN 10 rəqəmdən ibarət olmalıdır.', phrase: 'VÖEN-i 10 rəqəmlə yazın' },
  contactNameMissing: { under: 'Məsul şəxsin adını daxil edin.', phrase: 'məsul şəxsin adını daxil edin' },
  contactEmailMissing: { under: 'E-poçt ünvanını daxil edin.', phrase: 'e-poçt ünvanını daxil edin' },
  contactEmailBad: { under: 'Düzgün e-poçt ünvanı daxil edin.', phrase: 'e-poçt ünvanını düzgün formatda yazın' },
  contactPhoneBad: { under: 'Telefon nömrəsini tam yazın.', phrase: 'telefon nömrəsini tam yazın' },
}

const EMAIL = /^[^@\s]+@[^@\s]+\.[^@\s]+$/

/** "+994 50 123 45 67" from up to nine subscriber digits. */
function showPhone(digits: string): string {
  if (!digits) return ''
  const parts = [digits.slice(0, 2), digits.slice(2, 5), digits.slice(5, 7), digits.slice(7, 9)].filter(Boolean)
  return `+994 ${parts.join(' ')}`
}

/** What the operator typed → the subscriber's nine digits. Takes "+994 …", "0…" and bare numbers alike. */
function readPhone(typed: string, previous: string): string {
  let d = typed.replace(/\D/g, '')
  // Deleting the space after "+994" must not resurrect the prefix as digits.
  if (typed.trim() === '+994' || typed.trim() === '+99') return ''
  if (d.startsWith('994')) d = d.slice(3)
  else if (d.startsWith('0')) d = d.slice(1)
  if (d.length > 9 && previous.length === 9) return previous
  return d.slice(0, 9)
}

function sentence(phrases: string[]): string {
  if (phrases.length === 0) return ''
  const text = phrases.length === 1 ? phrases[0] : `${phrases.slice(0, -1).join(', ')} və ${phrases[phrases.length - 1]}`
  return `${text.charAt(0).toLocaleUpperCase('az')}${text.slice(1)}.`
}

/**
 * «Yeni şirkət» — the registration form, its error state and its success screen (Figma 6:542, 7:2, 7:194).
 *
 * What it creates is what the console always created — the company, its first branch, two shift templates
 * and its admin — plus what the form now asks for: VÖEN, sector, the responsible person (who becomes the
 * admin and gets the login invitation by e-mail), the branch's address and the initial status.
 */
export function NewTenantPage() {
  const navigate = useNavigate()
  const canManage = useCan('ManageTenants')
  const [industries, setIndustries] = useState<string[]>([])
  const [form, setForm] = useState({
    displayName: '', taxId: '', industry: '', contactName: '', contactEmail: '', contactPhone: '',
    locationName: '', locationAddress: '', active: true,
    // The console's old order is still allowed: build the company first, hand it over when it is ready.
    inviteLater: false,
  })
  const [problems, setProblems] = useState<Partial<Record<Field, string>>>({})
  const [submitted, setSubmitted] = useState(false)
  const [saving, setSaving] = useState(false)
  const [serverError, setServerError] = useState<string | null>(null)
  const [created, setCreated] = useState<CreateTenantResult | null>(null)
  const refs = {
    displayName: useRef<HTMLInputElement>(null),
    taxId: useRef<HTMLInputElement>(null),
    contactName: useRef<HTMLInputElement>(null),
    contactEmail: useRef<HTMLInputElement>(null),
    contactPhone: useRef<HTMLInputElement>(null),
  }

  useEffect(() => {
    void getIndustries().then(({ status, data }) => { if (status === 200 && Array.isArray(data)) setIndustries(data) })
  }, [])

  function validate(f = form): Partial<Record<Field, string>> {
    const out: Partial<Record<Field, string>> = {}
    if (!f.displayName.trim()) out.displayName = 'displayNameMissing'
    if (f.taxId && !/^\d{10}$/.test(f.taxId)) out.taxId = 'taxIdBad'
    if (!f.contactName.trim()) out.contactName = 'contactNameMissing'
    if (!f.contactEmail.trim()) out.contactEmail = 'contactEmailMissing'
    else if (!EMAIL.test(f.contactEmail.trim())) out.contactEmail = 'contactEmailBad'
    if (f.contactPhone && f.contactPhone.length < 9) out.contactPhone = 'contactPhoneBad'
    return out
  }

  function update<K extends keyof typeof form>(key: K, value: (typeof form)[K]) {
    const next = { ...form, [key]: value }
    setForm(next)
    // Once the operator has been told what is wrong, the list follows their typing — a fixed field drops out.
    if (submitted) setProblems(validate(next))
  }

  function focusFirst(p: Partial<Record<Field, string>>) {
    const order: Field[] = ['displayName', 'taxId', 'contactName', 'contactEmail', 'contactPhone']
    const first = order.find((k) => p[k])
    if (first) refs[first].current?.focus()
  }

  async function submit(e: FormEvent) {
    e.preventDefault()
    setSubmitted(true)
    setServerError(null)
    const found = validate()
    setProblems(found)
    if (Object.keys(found).length > 0) {
      window.scrollTo({ top: 0, behavior: 'smooth' })
      return
    }

    setSaving(true)
    const payload: Omit<CreateTenantInput, 'slug'> = {
      displayName: form.displayName.trim(),
      taxId: form.taxId || undefined,
      industry: form.industry || undefined,
      contactName: form.contactName.trim(),
      contactEmail: form.contactEmail.trim(),
      contactPhone: form.contactPhone ? `+994${form.contactPhone}` : undefined,
      locationName: form.locationName.trim() || undefined,
      locationAddress: form.locationAddress.trim() || undefined,
      isActive: form.active,
      sendInvite: !form.inviteLater,
    }
    // The hostname label is derived and never shown, so a clash cannot be handed back to the operator to fix
    // in a field they cannot see: a second «Yeni Şirkət MMC» takes the next free counter instead.
    const base = slugify(form.displayName) || 'sirket'
    let result = await createTenant({ ...payload, slug: base })
    for (let n = 2; n <= 20 && ['SlugTaken', 'SlugReserved', 'SlugInvalid'].includes(errorCodeOf(result.data)); n++) {
      result = await createTenant({ ...payload, slug: withSuffix(base, n) })
    }
    setSaving(false)

    if (result.status === 200 && result.data && !('error' in result.data)) {
      setCreated(result.data)
      announceTenantsChanged()
      window.scrollTo({ top: 0 })
      return
    }
    // A field the server refused is shown on that field, like the ones refused here.
    const code = errorCodeOf(result.data)
    const fieldOf: Record<string, [Field, string]> = {
      TaxIdInvalid: ['taxId', 'taxIdBad'],
      ContactEmailInvalid: ['contactEmail', 'contactEmailBad'],
      ContactPhoneInvalid: ['contactPhone', 'contactPhoneBad'],
      AdminPhoneInvalid: ['contactPhone', 'contactPhoneBad'],
    }
    if (fieldOf[code]) {
      const [field, problem] = fieldOf[code]
      const p = { [field]: problem }
      setProblems(p)
      focusFirst(p)
    } else {
      setServerError(errorText(result.data, 'Şirkət yaradılmadı. Bir az sonra yenidən cəhd edin.'))
    }
  }

  if (!canManage) {
    return (
      <div className="opx-card opx-card-pad">
        <h2 className="opx-card-t">Şirkət yaratmaq üçün icazəniz yoxdur</h2>
        <p className="opx-card-s">Bu əməliyyat «Tam səlahiyyət» rolunda olan operatorlar üçündür.</p>
      </div>
    )
  }

  if (created) return <Created result={created} />

  const problemKeys = (Object.keys(problems) as Field[]).filter((k) => problems[k])
  const step1 = form.displayName.trim().length > 0
  const step2 = form.contactName.trim().length > 0 && EMAIL.test(form.contactEmail.trim())
  const step3 = form.locationName.trim().length > 0

  const field = (key: Field) => ({
    className: `opx-input${problems[key] ? ' bad' : ''}`,
    'aria-invalid': problems[key] ? true : undefined,
    'aria-describedby': problems[key] ? `nt-${key}-err` : undefined,
    ref: refs[key],
  })
  const err = (key: Field) => problems[key] && (
    <div className="err" id={`nt-${key}-err`}>{PROBLEMS[problems[key]!].under}</div>
  )

  return (
    <form onSubmit={submit} noValidate>
      <div style={{ marginBottom: 22 }}>
        <Link to="/tenants" className="opx-back"><Icon name="backLeft" />Şirkətlərə qayıt</Link>
        <h1 className="opx-title" style={{ marginTop: 9 }}>Yeni şirkət</h1>
        <p className="opx-sub" style={{ marginTop: 3 }}>Şirkət məlumatlarını daxil edin və ilkin girişini hazırlayın.</p>
      </div>

      {problemKeys.length > 0 && (
        <div className="opx-errsum" role="alert">
          <Icon name="warningRed22" />
          <div>
            <b>{problemKeys.length === 1 ? '1 sahəni düzəldin' : `${problemKeys.length} sahəni düzəldin`}</b>
            <span>{sentence(problemKeys.map((k) => PROBLEMS[problems[k]!].phrase))}</span>
          </div>
          <button type="button" className="opx-link" onClick={() => focusFirst(problems)}>İlk səhvə keç →</button>
        </div>
      )}
      {serverError && (
        <div className="opx-errsum" role="alert">
          <Icon name="warningRed22" />
          <div><b>Şirkət yaradılmadı</b><span>{serverError}</span></div>
        </div>
      )}

      <div className="opx-form-grid">
        <div className="opx-card opx-form">
          <section className="opx-form-sec">
            <div className="opx-form-head">
              <h2 className="opx-card-t">Şirkət məlumatları</h2>
              <span className="req">* Məcburi sahə</span>
            </div>
            <p className="opx-card-s">Şirkətin əsas qeydiyyat məlumatlarını daxil edin.</p>
            <div className="opx-fields">
              <div className="opx-field full">
                <label htmlFor="nt-displayName">Şirkətin adı *</label>
                <input id="nt-displayName" {...field('displayName')} value={form.displayName} placeholder="Şirkətin tam adını daxil edin"
                  autoComplete="organization" onChange={(e) => update('displayName', e.target.value)} />
                {err('displayName')}
              </div>
              <div className="opx-field">
                <label htmlFor="nt-taxId">VÖEN</label>
                <input id="nt-taxId" {...field('taxId')} value={form.taxId} placeholder="10 rəqəmli VÖEN" inputMode="numeric" maxLength={10}
                  onChange={(e) => update('taxId', e.target.value.replace(/\D/g, '').slice(0, 10))} />
                {err('taxId')}
              </div>
              <div className="opx-field">
                <label htmlFor="nt-industry">Fəaliyyət sahəsi</label>
                <div className="opx-input-wrap">
                  <select id="nt-industry" className={`opx-input${form.industry ? '' : ' placeholder'}`} value={form.industry}
                    onChange={(e) => update('industry', e.target.value)}>
                    <option value="">Sahə seçin</option>
                    {industries.map((i) => <option key={i} value={i}>{i}</option>)}
                  </select>
                  <Icon name="chevronDown" />
                </div>
              </div>
            </div>
          </section>

          <section className="opx-form-sec">
            <h2 className="opx-card-t">Əlaqə məlumatları</h2>
            <p className="opx-card-s">Şirkət üzrə məsul şəxsin məlumatları.</p>
            <div className="opx-fields">
              <div className="opx-field">
                <label htmlFor="nt-contactName">Məsul şəxsin adı *</label>
                <input id="nt-contactName" {...field('contactName')} value={form.contactName} placeholder="Ad və soyad" autoComplete="name"
                  onChange={(e) => update('contactName', e.target.value)} />
                {err('contactName')}
              </div>
              <div className="opx-field hang">
                <label htmlFor="nt-contactEmail">E-poçt ünvanı *</label>
                <input id="nt-contactEmail" {...field('contactEmail')} type="email" value={form.contactEmail} placeholder="admin@sirket.az"
                  autoComplete="email" onChange={(e) => update('contactEmail', e.target.value)} />
                {err('contactEmail') || <div className="hint">Dəvət bu ünvana göndəriləcək.</div>}
              </div>
              <div className="opx-field">
                <label htmlFor="nt-contactPhone">Telefon nömrəsi</label>
                <input id="nt-contactPhone" {...field('contactPhone')} type="tel" inputMode="tel" value={showPhone(form.contactPhone)}
                  placeholder="+994 __ ___ __ __" autoComplete="tel"
                  onChange={(e) => update('contactPhone', readPhone(e.target.value, form.contactPhone))} />
                {err('contactPhone')}
              </div>
              <div className="opx-field" style={{ paddingTop: 14 }}>
                <span className="lbl" style={{ marginBottom: 0 }}>İlkin giriş rolu</span>
                <div className="static">Şirkət administratoru</div>
              </div>
            </div>
          </section>

          <section className="opx-form-sec">
            <h2 className="opx-card-t">İlk filial</h2>
            <p className="opx-card-s">İstəyə bağlıdır. Filialı daha sonra da əlavə edə bilərsiniz.</p>
            <div className="opx-fields">
              <div className="opx-field">
                <label htmlFor="nt-locationName">Filialın adı</label>
                <input id="nt-locationName" className="opx-input" value={form.locationName} placeholder="Məsələn, Baş ofis"
                  onChange={(e) => update('locationName', e.target.value)} />
              </div>
              <div className="opx-field">
                <label htmlFor="nt-locationAddress">Filialın ünvanı</label>
                <input id="nt-locationAddress" className="opx-input" value={form.locationAddress} placeholder="Ünvanı daxil edin"
                  autoComplete="street-address" onChange={(e) => update('locationAddress', e.target.value)} />
              </div>
            </div>
            <div className="opx-info">
              <Icon name="helpBlue" />
              <span style={{ flex: 1 }}>
                {form.inviteLater
                  ? 'Dəvət indi göndərilməyəcək — şirkəti qurduqdan sonra «Parametrlər» bölməsindən «Dəvəti göndər» ilə göndərin.'
                  : 'Şirkət yaradıldıqdan sonra məsul şəxsə giriş dəvəti göndəriləcək.'}
              </span>
              <label style={{ display: 'inline-flex', alignItems: 'center', gap: 8, whiteSpace: 'nowrap', cursor: 'pointer', color: '#152238', fontWeight: 500 }}>
                <input type="checkbox" checked={form.inviteLater} onChange={(e) => update('inviteLater', e.target.checked)} />
                Sonra göndərəcəyəm
              </label>
            </div>
          </section>
        </div>

        <aside className="opx-aside">
          <div className="opx-card" style={{ padding: '22px 23px 40px' }}>
            <h2 className="opx-card-t">Qeydiyyat bələdçisi</h2>
            <p className="opx-card-s" style={{ marginTop: 7 }}>Yeni şirkəti üç sadə bölmə ilə hazırlayın.</p>
            <ol className="opx-steps" style={{ listStyle: 'none', padding: 0, marginBottom: 0 }}>
              <li className={`opx-step${step1 ? ' done' : ''}`}>
                <span className="opx-step-n">1</span>
                <div><b>Şirkət məlumatları</b><span>Ad, VÖEN və fəaliyyət sahəsi</span></div>
              </li>
              <li className={`opx-step${step2 ? ' done' : ''}`}>
                <span className="opx-step-n">2</span>
                <div><b>Əlaqə məlumatları</b><span>Məsul şəxs və giriş dəvəti</span></div>
              </li>
              <li className={`opx-step${step3 ? ' done' : ''}`}>
                <span className="opx-step-n">3</span>
                <div><b>İlk filial</b><span>İstəyə bağlı ilkin filial</span></div>
              </li>
            </ol>
          </div>

          <div className="opx-card" style={{ padding: '21px 23px 36px' }}>
            <h2 className="opx-card-t" style={{ fontSize: 17, lineHeight: '24px' }}>İlkin status</h2>
            <p className="opx-card-s">Şirkətin platformaya girişini seçin.</p>
            <div className="opx-status-opts" role="radiogroup" aria-label="İlkin status">
              <button type="button" role="radio" aria-checked={form.active} className={`opx-status-opt${form.active ? ' on' : ''}`}
                onClick={() => update('active', true)}>
                {form.active && <Icon name="checkBlue" />}
                Aktiv
              </button>
              <button type="button" role="radio" aria-checked={!form.active} className={`opx-status-opt${!form.active ? ' on' : ''}`}
                onClick={() => update('active', false)}>
                {!form.active && <Icon name="checkBlue" />}
                Passiv
              </button>
            </div>
            <p className="opx-status-note">
              {form.active
                ? 'Aktiv şirkət dəvəti qəbul etdikdən sonra platformadan istifadə edə bilər.'
                : 'Passiv şirkətin ünvanı açılmır və dəvət göndərilmir. Aktiv etdikdən sonra «Dəvəti göndər» ilə göndərin.'}
            </p>
          </div>

          <div className="opx-dark-card">
            <Icon name="shieldLight" />
            <h3>Nəzarət sizdə qalır</h3>
            <p>Məsul şəxs yalnız öz şirkətinin məlumatlarını idarə edəcək.</p>
            <p>İşçilər və filiallar şirkət yaradıldıqdan sonra əlavə edilə bilər.</p>
          </div>
        </aside>
      </div>

      <div className="opx-actionbar">
        <p>{problemKeys.length > 0 ? 'Daxil etdiyiniz məlumatlar saxlanılıb. Səhvləri düzəldin.' : 'Yaratmazdan əvvəl məlumatları nəzərdən keçirin.'}</p>
        <button type="button" className="opx-btn" onClick={() => navigate('/tenants')}>Ləğv et</button>
        <button className="opx-btn primary" disabled={saving}>
          <Icon name="plusWhite" />
          {saving ? 'Yaradılır…' : 'Şirkəti yarat'}
        </button>
      </div>
    </form>
  )
}

/** «Şirkət uğurla yaradıldı» (7:194). */
function Created({ result }: { result: CreateTenantResult }) {
  const navigate = useNavigate()
  const [copied, setCopied] = useState(false)
  const actions = useTenantDialogs({ onChanged: () => {} })
  const tenant: TenantRef = {
    id: result.id, displayName: result.displayName, isActive: result.isActive, hasAdmin: true,
    employeeCount: 1, locationCount: 1, plan: null, maxEmployees: null, maxLocations: null, monthlyPriceOverride: null,
    trialEndsAtUtc: null, disabledFeatures: [], taxId: null, industry: null, contactName: result.adminName,
    contactEmail: result.adminEmail, contactPhone: result.adminPhone,
  }
  const identifier = result.adminEmail ?? (result.adminPhone ? `0${result.adminPhone}` : '')

  // Adding staff and branches happens inside the company's own panel, so the next steps borrow a seat there —
  // which a passive company cannot give; it opens the details screen instead.
  function next(landing: string, tab: string) {
    if (result.isActive) void actions.open.impersonate(tenant, landing)
    else navigate(`/tenants/${result.id}?tab=${tab}`)
  }

  return (
    <div>
      <h1 className="opx-title">Yeni şirkət</h1>
      <p className="opx-sub" style={{ marginTop: 3 }}>Qeydiyyatın tamamlanması</p>

      <div className="opx-done">
        <div className="opx-done-ico"><Icon name="checkGreen34" /></div>
        <h2>Şirkət uğurla yaradıldı</h2>
        <p>{result.isActive ? 'Yeni şirkət artıq platformada idarə olunmağa hazırdır.' : 'Şirkət passiv yaradıldı — aktiv edənə qədər heç kim daxil ola bilməz.'}</p>

        <div className="opx-summary">
          <div><span>Şirkət</span><span>{result.displayName}</span></div>
          <div><span>Status</span><span className={result.isActive ? 'ok' : 'off'}>{result.isActive ? 'Aktiv' : 'Passiv'}</span></div>
          <div><span>Administrator</span><span>{identifier || '—'}</span></div>
        </div>

        {result.inviteSent ? (
          <div className="opx-okline"><Icon name="checkGreen" />Giriş dəvəti {result.adminEmail} ünvanına göndərildi.</div>
        ) : result.adminEmail && !result.inviteError ? (
          // Held back on purpose («Sonra göndərəcəyəm»): the PIN issued now is replaced when the invitation goes.
          <div className="opx-okline warn">
            <Icon name="warningAmber" />
            Dəvət hələ göndərilməyib. Şirkəti qurduqdan sonra şirkətin «Parametrlər» bölməsindən «Dəvəti göndər» ilə göndərin.
          </div>
        ) : result.tempPin ? (
          <>
            <div className="opx-okline warn">
              <Icon name="warningAmber" />
              Dəvət e-poçtla göndərilmədi. {INVITE_REASON[result.inviteError ?? ''] ?? ''}
            </div>
            {result.isActive && (
              <div className="opx-handover">
                Məsul şəxsə bu məlumatları çatdırın — PIN yalnız indi görünür:
                <dl>
                  <dt>Giriş</dt><dd>{LOGIN_URL}</dd>
                  <dt>Giriş adı</dt><dd>{identifier}</dd>
                  <dt>Müvəqqəti PIN</dt><dd className="pin">{result.tempPin}</dd>
                </dl>
                <button
                  type="button"
                  className="opx-btn"
                  style={{ height: 36, fontSize: 13 }}
                  onClick={() => {
                    void navigator.clipboard?.writeText(handoverText(LOGIN_URL, identifier, result.tempPin!)).then(() => {
                      setCopied(true)
                      setTimeout(() => setCopied(false), 1500)
                    }).catch(() => {})
                  }}
                >
                  {copied ? '✓ Kopyalandı' : 'Məlumatları kopyala'}
                </button>
              </div>
            )}
          </>
        ) : null}

        <h3 className="opx-next-t">Növbəti addımlar</h3>
        <div className="opx-next">
          <button type="button" className="opx-next-item" onClick={() => next('/admin/employees', 'employees')}>
            <Icon name="usersBlue22" />
            <div><b>İşçiləri əlavə edin</b><span>İşçi siyahısını yaradın və ya idxal edin.</span></div>
            <Icon name="chevronRight" />
          </button>
          <button type="button" className="opx-next-item" onClick={() => next('/admin/locations', 'locations')}>
            <Icon name="buildingBlue22" />
            <div><b>Filialları qurun</b><span>Şirkətin fəaliyyət məkanlarını əlavə edin.</span></div>
            <Icon name="chevronRight" />
          </button>
        </div>
        {actions.error && <div className="opx-modal-err">{actions.error}</div>}

        <div className="opx-done-foot">
          <Link to="/tenants" className="opx-btn">Şirkətlərə qayıt</Link>
          <Link to={`/tenants/${result.id}`} className="opx-btn primary">
            Şirkətə keç
            <Icon name="arrowWhite" />
          </Link>
        </div>
      </div>
      {actions.dialogs}
    </div>
  )
}
