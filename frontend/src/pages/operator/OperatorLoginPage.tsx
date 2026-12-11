import { useEffect, useState, type FormEvent } from 'react'
import { endedSessionNotice, forgetEndedSessionNotice } from '../../api/client'
import { BrandLogo } from '../../components/BrandLogo'
import { PinInput } from '../../components/PinInput'
import { useNavigate } from 'react-router-dom'
import { BYPASS_CODE_INVALID_TEXT, operatorLogin } from '../../api/auth'
import { useAuth } from '../../auth/AuthContext'
import { lockWait } from '../../lib/lockWait'
import { IconX } from '../../components/icons'

/**
 * Login for the operator console (admin.qrlog.az). Uses the cross-tenant operator-login endpoint, which
 * finds the account across every company AND requires the super-admin allowlist — a normal company admin
 * who lands here with correct credentials is refused server-side, so the shell never even paints for them.
 *
 * A locked-out operator may have a one-time «keçid kodu» (B1.1): the server command sends it to the owner's
 * Telegram. The way to type it appears only after the server has answered «too many attempts» — nobody else
 * ever sees it — and the code goes with the PIN, never instead of it.
 */
export function OperatorLoginPage() {
  const [email, setEmail] = useState('')
  const [password, setPassword] = useState('')
  const [error, setError] = useState<string | null>(null)
  // Why this screen is here, when a support session has just run out — said once.
  const [notice] = useState(endedSessionNotice)
  useEffect(() => { forgetEndedSessionNotice() }, [])
  const [loading, setLoading] = useState(false)
  // The break-glass code: offered once the server has said the account is locked, typed only if asked for.
  const [offerCode, setOfferCode] = useState(false)
  const [codeOpen, setCodeOpen] = useState(false)
  const [code, setCode] = useState('')
  const { saveToken } = useAuth()
  const navigate = useNavigate()

  async function onSubmit(e: FormEvent) {
    e.preventDefault()
    setError(null)
    setLoading(true)
    const bypassCode = codeOpen && code.trim() ? code.trim() : undefined
    try {
      const { status, data } = await operatorLogin(email, password, bypassCode)
      const answer = data && typeof data === 'object' && 'error' in data ? data : null
      if (status === 200 && data && 'token' in data) {
        saveToken(data.token)
        navigate('/', { replace: true })
      } else if (status === 429) {
        const m = answer?.minutes ? answer.minutes : 5
        setError(`Çox sayda cəhd — ${lockWait(m)} sonra yenidən cəhd edin`)
        setOfferCode(true)
      } else if (status === 401 && answer?.error === 'BypassCodeInvalid') {
        setError(BYPASS_CODE_INVALID_TEXT)
      } else if (status === 401 && bypassCode && answer?.error === 'InvalidCredentials' && typeof answer.remaining === 'number') {
        // A wrong PIN with a code: the code allows three, and says how many are left.
        setError(answer.remaining > 0
          ? `PIN yanlışdır — ${answer.remaining} cəhd qalıb`
          : 'PIN yanlışdır. Bu keçid kodu artıq işləmir — yeni kod lazımdır')
      } else {
        // Deliberately one message for wrong-PIN and not-an-operator: the endpoint doesn't distinguish.
        setError('Giriş məlumatları yanlışdır və ya bu hesabın operator icazəsi yoxdur')
      }
    } catch {
      setError('Serverə qoşulmaq mümkün olmadı')
    } finally {
      setLoading(false)
    }
  }

  return (
    <div
      style={{
        minHeight: '100vh',
        display: 'flex',
        alignItems: 'center',
        justifyContent: 'center',
        background: 'var(--c900)',
        padding: 16,
      }}
    >
      <div style={{ width: '100%', maxWidth: 380 }}>
        <div style={{ textAlign: 'center', marginBottom: 28 }}>
          {/* The same mark the rest of the app shows. This screen used to point at /brand/qrlog.svg —
              a sentinel path, not a picture anyone drew — so the console opened on a logo the product
              had already replaced. */}
          <div style={{ display: 'flex', justifyContent: 'center', marginBottom: 10 }}>
            <BrandLogo size={52} />
          </div>
          <div style={{ fontSize: 13, color: 'var(--c400)', marginTop: 10 }}>SuperAdmin paneli</div>
        </div>

        <form onSubmit={onSubmit} style={{ background: '#fff', borderRadius: 20, padding: 28 }}>
          <div style={{ fontFamily: 'Manrope,sans-serif', fontWeight: 700, fontSize: 16, marginBottom: 18, color: 'var(--c900)' }}>
            SuperAdmin girişi
          </div>

          {notice && !error && (
            <div className="fb fb-info" style={{ marginBottom: 14 }}>
              <span>{notice}</span>
            </div>
          )}

          {error && (
            <div className="fb fb-err" style={{ marginBottom: 14 }}>
              <IconX />
              <span>{error}</span>
            </div>
          )}

          <div style={{ marginBottom: 12 }}>
            {/* An operator signs in with an email as often as a number, so unlike the staff screen this
                one keeps both — the label says so rather than making them guess. */}
            <label className="form-label" htmlFor="op-identifier">Email və ya telefon nömrəsi</label>
            <input
              id="op-identifier"
              className="inp"
              type="text"
              required
              autoComplete="username"
              value={email}
              onChange={(e) => setEmail(e.target.value)}
            />
          </div>
          <div style={{ marginBottom: 18 }}>
            <label className="form-label">PIN (4 rəqəm)</label>
            <PinInput value={password} onChange={setPassword} />
          </div>

          {codeOpen && (
            <div style={{ marginBottom: 18 }}>
              <label className="form-label" htmlFor="op-bypass-code">Keçid kodu</label>
              <input
                id="op-bypass-code"
                className="inp"
                type="text"
                autoComplete="one-time-code"
                autoCapitalize="characters"
                spellCheck={false}
                maxLength={20}
                placeholder="XXXX-XXXX-XXXX"
                value={code}
                onChange={(e) => setCode(e.target.value)}
              />
              <div style={{ fontSize: 12, color: 'var(--c500)', marginTop: 6 }}>
                Kod sahibin Telegram-ına gəlir; 30 dəqiqə və 3 PIN cəhdi üçün keçərlidir.
              </div>
            </div>
          )}

          <button type="submit" disabled={loading} className="btn btn-primary btn-bl btn-lg">
            {loading ? 'Yoxlanılır…' : 'Daxil ol'}
          </button>

          {offerCode && !codeOpen && (
            <button
              type="button"
              onClick={() => setCodeOpen(true)}
              style={{
                marginTop: 12,
                background: 'none',
                border: 'none',
                color: 'var(--c500)',
                fontSize: 12,
                cursor: 'pointer',
                textDecoration: 'underline',
                textUnderlineOffset: 2,
                padding: 0,
              }}
            >
              Keçid kodunuz var?
            </button>
          )}
        </form>
      </div>
    </div>
  )
}
