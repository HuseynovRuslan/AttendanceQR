import { useEffect, useRef, useState, type FormEvent } from 'react'
import { Navigate, useNavigate } from 'react-router-dom'
import { setInitialPin } from '../api/auth'
import { setMyReferencePhoto } from '../api/attendance'
import { useAuth } from '../auth/AuthContext'
import { roleHome } from '../lib/jwt'

/**
 * Forced first-login screen for a temp-PIN account (bulk import or an admin reset). Sets the employee's
 * own PIN, then — ONLY for a brand-new account with no reference photo yet — takes a reference selfie
 * (the face-audit baseline a link-activated account would have taken at activation). An existing
 * employee whose PIN was reset already has one, so `needsReferencePhoto` is false and the selfie step
 * is skipped, as is an ADMIN, who is handed the panel rather than a camera (see AuthController).
 * When shown, the step is always skippable — the reference falls back to auto-seeding from the first
 * check-in selfie, so nothing about it is worth trapping somebody on this screen for.
 */
export function SetPinPage() {
  const { saveToken, mustChangePin, role } = useAuth()
  const navigate = useNavigate()

  const [phase, setPhase] = useState<'pin' | 'photo'>('pin')

  // --- PIN step ---
  const [pin, setPin] = useState('')
  const [confirm, setConfirm] = useState('')
  const [error, setError] = useState<string | null>(null)
  const [loading, setLoading] = useState(false)

  // --- reference selfie step ---
  const videoRef = useRef<HTMLVideoElement | null>(null)
  const streamRef = useRef<MediaStream | null>(null)
  const [photo, setPhoto] = useState<string | null>(null)
  const [camReady, setCamReady] = useState(false)
  const [camError, setCamError] = useState(false)
  const [saving, setSaving] = useState(false)
  const [photoError, setPhotoError] = useState<string | null>(null)

  // Start the front camera when we reach the photo step; release it on leave.
  useEffect(() => {
    if (phase !== 'photo') return
    void startCamera()
    return () => stopCamera()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [phase])

  // Only guard the PIN step: once the PIN is set, mustChangePin is already false but we stay for the
  // photo step.
  if (!mustChangePin && phase === 'pin') return <Navigate to={roleHome(role)} replace />

  async function onSubmitPin(e: FormEvent) {
    e.preventDefault()
    setError(null)
    if (!/^\d{4}$/.test(pin)) {
      setError('PIN düz 4 rəqəm olmalıdır')
      return
    }
    if (pin !== confirm) {
      setError('PIN-lər uyğun gəlmir')
      return
    }
    setLoading(true)
    try {
      const { status, data } = await setInitialPin(pin)
      if (status === 200 && data && 'token' in data) {
        saveToken(data.token)
        // Only a brand-new account (no reference photo yet) enrols a selfie here. An existing employee
        // whose PIN was just reset already has one — sending them to re-shoot it would overwrite a good
        // baseline, so go straight home instead.
        if (data.needsReferencePhoto) setPhase('photo')
        else navigate(roleHome(role), { replace: true })
        return
      }
      const code = data && 'error' in data ? data.error : ''
      setError(
        code === 'PinInvalid'
          ? 'PIN düz 4 rəqəm olmalıdır'
          : code === 'PinTooWeak'
            ? 'Bu PIN çox sadədir — 1234, 0000, 1212 kimi PIN-lər qəbul edilmir'
            : code === 'NotDuringImpersonation'
              ? 'Dəstək sessiyasındasınız — PIN hesabın öz sahibinindir, onu siz təyin edə bilməzsiniz'
              : 'PIN təyin edilmədi',
      )
    } catch {
      setError('Serverə qoşulmaq mümkün olmadı')
    } finally {
      setLoading(false)
    }
  }

  async function startCamera() {
    setCamError(false)
    if (!navigator.mediaDevices?.getUserMedia) {
      setCamError(true)
      return
    }
    try {
      const stream = await navigator.mediaDevices.getUserMedia({ video: { facingMode: 'user' }, audio: false })
      streamRef.current = stream
      const v = videoRef.current
      if (v) {
        v.srcObject = stream
        await v.play().catch(() => {})
      }
      setCamReady(true)
    } catch {
      setCamError(true)
      setCamReady(false)
    }
  }

  function stopCamera() {
    streamRef.current?.getTracks().forEach((t) => t.stop())
    streamRef.current = null
    const v = videoRef.current
    if (v) v.srcObject = null
    setCamReady(false)
  }

  function capturePhoto() {
    const v = videoRef.current
    if (!v || v.videoWidth === 0) return
    const w = Math.min(640, v.videoWidth)
    const scale = w / v.videoWidth
    const canvas = document.createElement('canvas')
    canvas.width = w
    canvas.height = Math.round(v.videoHeight * scale)
    const ctx = canvas.getContext('2d')
    if (!ctx) return
    ctx.drawImage(v, 0, 0, canvas.width, canvas.height)
    setPhoto(canvas.toDataURL('image/jpeg', 0.8)) // JPEG — encodable everywhere incl. iOS Safari
    stopCamera()
  }

  function retake() {
    setPhoto(null)
    void startCamera()
  }

  function goHome() {
    stopCamera()
    navigate(roleHome(role), { replace: true })
  }

  async function saveAndFinish() {
    if (!photo) return
    setSaving(true)
    setPhotoError(null)
    // The server keeps a reference only if the picture shows exactly one face (SEC-020), so a refusal
    // for THAT is said here and the camera reopens — it is the one answer a retake can fix. Anything
    // else stays best-effort, as before: already set, the face service unable to say, a storage hiccup
    // or no signal must not trap the employee — the reference still auto-seeds from a later check-in.
    let code = ''
    try {
      const { status, data } = await setMyReferencePhoto(photo)
      if (status === 400 && data && 'error' in data) code = data.error
    } catch {
      /* best-effort */
    }
    setSaving(false)
    const retakeReason =
      code === 'NoFace'
        ? 'Şəkildə üz görünmədi. Üzünüzü aydın kameraya tutub yenidən çəkin.'
        : code === 'MultipleFaces'
          ? 'Şəkildə bir neçə üz var. Kadrda yalnız siz olun və yenidən çəkin.'
          : code === 'InvalidPhoto'
            ? 'Şəkil oxunmadı. Yenidən çəkin.'
            : null
    if (retakeReason) {
      setPhotoError(retakeReason)
      retake()
      return
    }
    goHome()
  }

  const pinInputClass =
    'w-full rounded-xl border border-slate-200 bg-white px-3 py-3 text-center text-xl tracking-widest focus:border-blue-500 focus:outline-none focus:ring-2 focus:ring-blue-200'

  if (phase === 'photo') {
    return (
      <div className="flex min-h-screen flex-col items-center justify-center bg-slate-50 p-4 text-slate-900">
        <div className="w-full max-w-sm rounded-3xl border border-slate-100 bg-white p-6 shadow-sm">
          <h1 className="text-center text-xl font-bold">Referans şəkli çəkin</h1>
          <p className="mt-1 text-center text-sm text-slate-500">
            Üzünüzü aydın kameraya tutun — bu şəkil davamiyyət yoxlaması üçün nümunədir.
          </p>

          <div
            className="mt-4 overflow-hidden rounded-2xl border border-slate-200 bg-slate-900"
            style={{ aspectRatio: '3 / 4' }}
          >
            {photo ? (
              <img src={photo} alt="Referans" className="h-full w-full object-cover" />
            ) : (
              <video ref={videoRef} playsInline muted autoPlay className="h-full w-full -scale-x-100 object-cover" />
            )}
          </div>

          {photoError && !photo && (
            <p role="alert" className="mt-3 text-center text-sm text-amber-700">
              {photoError}
            </p>
          )}

          {camError ? (
            <>
              <p className="mt-3 text-center text-sm text-amber-700">
                Kamera açılmadı — indi keçə bilərsiniz, referans ilk girişinizdə çəkiləcək.
              </p>
              <button
                onClick={goHome}
                className="mt-3 w-full rounded-2xl bg-slate-200 py-3 font-semibold text-slate-700"
              >
                Keç
              </button>
            </>
          ) : photo ? (
            <div className="mt-3 flex gap-2">
              <button onClick={retake} className="flex-1 rounded-2xl bg-slate-100 py-3 font-semibold text-slate-700">
                Yenidən çək
              </button>
              <button
                onClick={saveAndFinish}
                disabled={saving}
                className="flex-1 rounded-2xl bg-blue-600 py-3 font-bold text-white transition disabled:opacity-50"
              >
                {saving ? 'Saxlanır…' : 'Təsdiqlə'}
              </button>
            </div>
          ) : (
            <>
              <button
                onClick={capturePhoto}
                disabled={!camReady}
                className="mt-3 w-full rounded-2xl bg-blue-600 py-3 text-lg font-bold text-white transition disabled:opacity-50"
              >
                📷 Şəkil çək
              </button>
              {/* A way past, even when the camera works. It used to exist only if the camera FAILED,
                  which made a working camera the one thing that could trap someone on this screen —
                  and the reference is seeded from the first check-in selfie anyway, so nothing is
                  lost by taking it later. */}
              <button
                onClick={goHome}
                className="mt-2 w-full rounded-2xl py-2 text-sm font-semibold text-slate-500"
              >
                Sonra çəkərəm
              </button>
            </>
          )}
        </div>
      </div>
    )
  }

  return (
    <div className="flex min-h-screen flex-col items-center justify-center bg-slate-50 p-4 text-slate-900">
      <form onSubmit={onSubmitPin} className="w-full max-w-sm rounded-3xl border border-slate-100 bg-white p-6 shadow-sm">
        <h1 className="text-center text-xl font-bold">Öz PIN-inizi təyin edin</h1>
        <p className="mt-2 text-center text-sm text-slate-500">
          Bu ilk girişdir. Təhlükəsizlik üçün müvəqqəti PIN-i öz PIN-inizlə əvəz edin.
        </p>

        {error && (
          <div className="mt-4 rounded-lg bg-red-50 p-3 text-center text-base font-medium text-red-700">{error}</div>
        )}

        <div className="mt-5 flex flex-col gap-4">
          <div>
            <label className="mb-1 block text-sm text-slate-500">Yeni PIN (4 rəqəm)</label>
            <input
              type="password"
              inputMode="numeric"
              maxLength={4}
              required
              autoComplete="new-password"
              value={pin}
              onChange={(e) => setPin(e.target.value.replace(/\D/g, '').slice(0, 4))}
              className={pinInputClass}
            />
          </div>
          <div>
            <label className="mb-1 block text-sm text-slate-500">Yeni PIN-i təkrarlayın</label>
            <input
              type="password"
              inputMode="numeric"
              maxLength={4}
              required
              autoComplete="new-password"
              value={confirm}
              onChange={(e) => setConfirm(e.target.value.replace(/\D/g, '').slice(0, 4))}
              className={pinInputClass}
            />
          </div>

          <button
            type="submit"
            disabled={loading}
            className="w-full rounded-2xl bg-blue-600 py-4 text-lg font-bold text-white transition hover:bg-blue-700 disabled:opacity-50"
          >
            {loading ? 'Yadda saxlanır…' : 'Davam et'}
          </button>
        </div>
      </form>
    </div>
  )
}
