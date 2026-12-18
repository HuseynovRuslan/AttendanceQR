import { useCallback, useEffect, useRef, useState } from 'react'
import { SubPageHeader } from '../components/SubPageHeader'
import { GpsHelp } from '../components/GpsHelp'
import { CameraHelp, cameraFailKind, type CameraFailKind } from '../components/CameraHelp'
import { IconCamera, IconMapPin } from '../components/icons'
import { activeEmployeeId } from '../api/client'
import { getMySiteVisits, type SiteVisit, type SiteVisitBody } from '../api/siteVisits'
import { useAuth } from '../auth/AuthContext'
import { holdReloads } from '../lib/chunkLoad'
import { COMPANY_FEATURE } from '../lib/companyFeatures'
import { useCompanyFeatureScreen } from '../lib/companyFeatureScreen'
import { fmtDateTime } from '../lib/format'
import { getPosition, type GeoFailKind } from '../lib/geo'
import { switchPending } from '../lib/switchReload'
import { mockLocationNow } from '../lib/mockLocation'
import { dropVisit, saveVisit, VISITS_CHANGED, visitsOf, type QueuedVisit } from '../lib/siteVisitQueue'
import {
  ACCURACY_LIMIT_METERS, classifyAnswer, errorOf, isRetake, newVisitId, NOTE_MAX, queued, refusalText, sendVisitAs,
  STATUS_LABEL, syncSiteVisits,
} from '../lib/siteVisits'

type Fix = { latitude: number; longitude: number; accuracy: number | null }
// 'queued': no line. 'held': the line was there and the server could not take the visit (a 5xx — say, the photo
// store down). Both keep the visit on the phone; only the first is the employee's connection, and saying «İnternet
// yoxdur» to somebody with full bars sent them looking for a fault on their own phone (seen locally, 2026-12-07).
type Done = 'verified' | 'pending' | 'review' | 'queued' | 'held'

type Step =
  | { kind: 'idle' }
  | { kind: 'locating'; secondsLeft: number | null }
  | { kind: 'gpsFailed'; geo: GeoFailKind }
  | { kind: 'camera' }
  | { kind: 'cameraFailed'; cam: CameraFailKind }
  | { kind: 'review'; photo: string }
  | { kind: 'sending'; photo: string }
  | { kind: 'done'; result: Done }
  | { kind: 'final'; code: string }

/** A front camera that neither opens nor fails — some phones never answer — is a failure after this. */
const CAMERA_OPEN_MS = 12_000

const DONE_TEXT: Record<Done, string> = {
  verified: 'Ziyarət qeyd olundu ✓',
  pending: 'Ziyarət qeyd olundu. Üz yoxlaması bir az sonra tamamlanacaq.',
  review: 'Ziyarət qeyd olundu. Rəhbəriniz baxıb təsdiqləyəcək.',
  queued: 'İnternet yoxdur — ziyarət telefonda saxlanıldı. Bağlantı olanda özü göndəriləcək.',
  held: 'Server ziyarəti indi qəbul edə bilmədi — ziyarət telefonda saxlanıldı, bir azdan özü yenidən göndəriləcək.',
}

const CHIP: Record<SiteVisit['status'], string> = {
  Verified: 'bg-emerald-50 text-emerald-800 ring-emerald-200',
  Approved: 'bg-emerald-50 text-emerald-800 ring-emerald-200',
  Pending: 'bg-sky-50 text-sky-800 ring-sky-200',
  NeedsReview: 'bg-amber-50 text-amber-800 ring-amber-200',
  Rejected: 'bg-red-50 text-red-700 ring-red-200',
}

/**
 * «Ziyarətlər» — record that one was at a client or a site: where (one GPS reading), who (a live selfie, checked against
 * the reference photo) and a short note. One moment, nothing continuous, nothing to do with check-in or check-out.
 *
 * Built for an old phone on a weak line. The position is asked first and the camera after it — never both at once,
 * which crashes the Android app — and the selfie comes from the live camera, never from the gallery. With no line the
 * visit is kept on the phone (lib/siteVisitQueue) and sent when there is one; the screen says which happened.
 */
export function SiteVisitPage() {
  const feature = useCompanyFeatureScreen(COMPANY_FEATURE.SiteVisits)
  const enabled = feature === 'on'
  const { employeeId } = useAuth()
  const screenOwner = useRef(employeeId).current
  const [serverOff, setServerOff] = useState(false)
  const [step, setStep] = useState<Step>({ kind: 'idle' })
  const [fix, setFix] = useState<Fix | null>(null)
  const [mock, setMock] = useState<boolean | null>(null)
  const [note, setNote] = useState('')
  const [retake, setRetake] = useState<string | null>(null)
  const [sendError, setSendError] = useState<string | null>(null)
  const [items, setItems] = useState<SiteVisit[] | null>(null)
  const [loadFailed, setLoadFailed] = useState(false)
  const [waiting, setWaiting] = useState<QueuedVisit[]>([])
  const [online, setOnline] = useState(typeof navigator === 'undefined' ? true : navigator.onLine)
  const videoRef = useRef<HTMLVideoElement | null>(null)
  const streamRef = useRef<MediaStream | null>(null)
  const capturedAt = useRef<string>('')
  /**
   * WHOSE visit the selfie on screen is — the account signed in when it was taken. It is sent and kept only as this
   * person, even if the phone has moved on to another account by the time «Göndər» is answered.
   */
  const capturedBy = useRef<string | null>(null)
  const visitId = useRef<string>(newVisitId())
  const mounted = useRef(true)

  function canCapture() {
    return !switchPending() && !!screenOwner && activeEmployeeId() === screenOwner
  }

  // Don't discard a photo waiting for the worker to confirm it. The send takes its
  // own hold synchronously, before the review closes.
  useEffect(() => {
    if (step.kind === 'review') return holdReloads()
  }, [step.kind])

  useEffect(() => {
    mounted.current = true
    return () => {
      mounted.current = false
    }
  }, [])

  const load = useCallback(async () => {
    if (activeEmployeeId() !== screenOwner) return
    setLoadFailed(false)
    try {
      const r = await getMySiteVisits()
      if (!mounted.current || activeEmployeeId() !== screenOwner) return
      if (r.status === 200 && Array.isArray(r.data)) setItems(r.data)
      else if (errorOf(r.data) === 'FeatureDisabled') setServerOff(true)
      else setLoadFailed(true)
    } catch {
      if (mounted.current) setLoadFailed(true)
    }
  }, [screenOwner])

  const loadWaiting = useCallback(async () => {
    const mine = await visitsOf(employeeId)
    if (mounted.current) setWaiting(mine)
  }, [employeeId])

  useEffect(() => {
    if (!enabled) return
    void load()
    void loadWaiting()
    // The queue sends in the background; when it changes, a sent visit moves from «on the phone» to the list.
    const changed = () => {
      void loadWaiting()
      void load()
    }
    window.addEventListener(VISITS_CHANGED, changed)
    return () => window.removeEventListener(VISITS_CHANGED, changed)
  }, [enabled, load, loadWaiting])

  useEffect(() => {
    const up = () => setOnline(true)
    const down = () => setOnline(false)
    window.addEventListener('online', up)
    window.addEventListener('offline', down)
    return () => {
      window.removeEventListener('online', up)
      window.removeEventListener('offline', down)
    }
  }, [])

  const stopCamera = useCallback(() => {
    streamRef.current?.getTracks().forEach((t) => t.stop())
    streamRef.current = null
    if (videoRef.current) videoRef.current.srcObject = null
  }, [])

  // The camera runs only while its step is on screen, and is always let go of.
  useEffect(() => {
    if (step.kind !== 'camera') return
    let cancelled = false
    void (async () => {
      if (!navigator.mediaDevices?.getUserMedia) {
        setStep({ kind: 'cameraFailed', cam: 'insecure' })
        return
      }
      try {
        const stream = await Promise.race([
          navigator.mediaDevices.getUserMedia({ video: { facingMode: 'user' }, audio: false }),
          new Promise<never>((_, reject) => setTimeout(() => reject(new Error('camera did not answer')), CAMERA_OPEN_MS)),
        ])
        if (cancelled) {
          stream.getTracks().forEach((t) => t.stop())
          return
        }
        streamRef.current = stream
        const v = videoRef.current
        if (v) {
          v.srcObject = stream
          await v.play().catch(() => {})
        }
      } catch (err) {
        if (!cancelled) setStep({ kind: 'cameraFailed', cam: cameraFailKind(err) })
      }
    })()
    return () => {
      cancelled = true
      stopCamera()
    }
  }, [step.kind, stopCamera])

  async function start() {
    if (!canCapture()) return
    setRetake(null)
    setSendError(null)
    setNote('')
    visitId.current = newVisitId()
    setStep({ kind: 'locating', secondsLeft: null })
    const geo = await getPosition((s) => {
      if (mounted.current) setStep({ kind: 'locating', secondsLeft: s })
    })
    if (!mounted.current) return
    if (!geo.ok) {
      setStep({ kind: 'gpsFailed', geo: geo.kind })
      return
    }
    // Asked only now: the Android app reads it off the position the permission above has just allowed.
    const isMock = await mockLocationNow()
    if (!mounted.current || !canCapture()) return
    if (isMock === true) {
      setStep({ kind: 'final', code: 'MockLocation' })
      return
    }
    setMock(isMock)
    setFix({
      latitude: geo.coords.latitude,
      longitude: geo.coords.longitude,
      accuracy: Number.isFinite(geo.coords.accuracy) ? Math.round(geo.coords.accuracy) : null,
    })
    setStep({ kind: 'camera' })
  }

  function capture() {
    if (!canCapture()) return
    const v = videoRef.current
    if (!v || v.videoWidth === 0) {
      setRetake('Kamera hələ hazır deyil. Bir neçə saniyə gözləyin və yenidən basın.')
      return
    }
    const w = Math.min(640, v.videoWidth)
    const canvas = document.createElement('canvas')
    canvas.width = w
    canvas.height = Math.round(v.videoHeight * (w / v.videoWidth))
    const ctx = canvas.getContext('2d')
    if (!ctx) {
      setRetake('Şəkil çəkmək alınmadı. Yenidən cəhd edin.')
      return
    }
    ctx.drawImage(v, 0, 0, canvas.width, canvas.height)
    // JPEG: encodable on every phone, and what the face service reads.
    const photo = canvas.toDataURL('image/jpeg', 0.8)
    capturedAt.current = new Date().toISOString()
    // The screen and the token still agreed at capture. Keep this owner through review and send.
    capturedBy.current = screenOwner
    // A new selfie is a new visit: a refused one left nothing behind on the server.
    visitId.current = newVisitId()
    setRetake(null)
    setSendError(null)
    stopCamera()
    setStep({ kind: 'review', photo })
  }

  async function keepOnPhone(owner: string | null, body: SiteVisitBody): Promise<boolean> {
    if (!owner) return false
    try {
      await saveVisit(queued(owner, body))
      return true
    } catch {
      return false
    }
  }

  /**
   * Until the visit is answered or kept on the phone it exists only in this page's memory, so no reload may come in
   * between: not an app update, not an account switch (both wait for this hold, lib/chunkLoad and AuthContext).
   */
  async function send(photo: string) {
    // An account switch is waiting under its cover (lib/switchReload): this visit would go as the person leaving.
    if (switchPending()) return
    const release = holdReloads()
    try {
      await sendNow(photo)
    } finally {
      release()
    }
  }

  async function sendNow(photo: string) {
    if (!fix) return
    // The visit's owner, fixed when its selfie was taken — not whoever is signed in when the answer comes.
    const owner = capturedBy.current
    const trimmed = note.trim()
    if (trimmed.length > NOTE_MAX) {
      setSendError(refusalText('NoteTooLong'))
      return
    }
    const body: SiteVisitBody = {
      clientVisitId: visitId.current,
      latitude: fix.latitude,
      longitude: fix.longitude,
      accuracyMeters: fix.accuracy,
      capturedAtUtc: capturedAt.current || new Date().toISOString(),
      offline: false,
      mockLocation: mock,
      note: trimmed || null,
      photoBase64: photo,
    }
    setSendError(null)
    setStep({ kind: 'sending', photo })

    const onPhone = async (result: 'queued' | 'held') => {
      if (await keepOnPhone(owner, body)) {
        if (mounted.current) setStep({ kind: 'done', result })
        void syncSiteVisits()
      } else if (mounted.current) {
        setSendError('Ziyarət göndərilmədi və telefonda da saxlanıla bilmədi. Bağlantı olanda yenidən «Göndər»ə basın.')
        setStep({ kind: 'review', photo })
      }
    }

    if (!navigator.onLine) {
      await onPhone('queued')
      return
    }
    // No owner at all (nobody signed in): nothing to send it as, and nothing to keep it under — the same answer as a
    // phone that cannot store it.
    if (!owner) {
      await onPhone('queued')
      return
    }
    try {
      // As its owner only (lib/siteVisits). With no token for them left on the phone this throws before anything is
      // sent, and the catch below keeps the visit under their name.
      const r = await sendVisitAs(owner, body)
      const answer = classifyAnswer(r.status, r.data)
      const code = errorOf(r.data)
      if (!mounted.current) {
        // The screen was closed while the visit was on its way: there is nothing left to show it on. Accepted: done.
        // Refused: kept with its reason and never sent again, as the queue keeps a refusal (lib/siteVisits), so the
        // list can tell the person why. Any other answer — the server in trouble, the session ended — the visit waits
        // on the phone, exactly as it would with the screen open; it used to be dropped here, unsent and unkept.
        const accepted = answer === 'sent' && r.data && !code
        if (accepted || code === 'FeatureDisabled') return
        if (answer === 'refused') {
          await saveVisit({ ...queued(owner, body), refused: { code: code ?? 'Refused', atMs: Date.now() } }).catch(() => {})
          return
        }
        await onPhone('held')
        return
      }
      if (answer === 'sent' && r.data && !code) {
        const visit = r.data as SiteVisit
        setStep({
          kind: 'done',
          result: visit.status === 'Verified' || visit.status === 'Approved' ? 'verified' : visit.status === 'Pending' ? 'pending' : 'review',
        })
        void load()
        return
      }
      if (code === 'FeatureDisabled') {
        setServerOff(true)
        setStep({ kind: 'final', code })
        return
      }
      if (answer === 'refused') {
        if (isRetake(code)) {
          setRetake(refusalText(code))
          setStep({ kind: 'camera' })
        } else {
          setStep({ kind: 'final', code: code ?? 'Refused' })
        }
        return
      }
      // The server is having trouble, or the session has ended: the visit waits on the phone, it is not lost.
      await onPhone('held')
    } catch {
      // No answer: kept, and sent again under the same id — if it did arrive, that is still one visit.
      await onPhone('queued')
    }
  }

  async function closeRefused(id: string) {
    await dropVisit(id).catch(() => {})
    void loadWaiting()
  }

  function reset() {
    stopCamera()
    setStep({ kind: 'idle' })
    setRetake(null)
    setSendError(null)
  }

  const off = feature === 'off' || serverOff
  // Nothing of the module before the answer is in — a visit started then could be one the server refuses.
  const ready = enabled && !serverOff
  const lowAccuracy = fix ? fix.accuracy == null || fix.accuracy > ACCURACY_LIMIT_METERS : false

  return (
    <div className="min-h-dvh bg-slate-50 pb-10">
      <SubPageHeader title="Ziyarət qeydləri" back="/menu" />
      <main className="mx-auto flex max-w-xl flex-col gap-4 px-4 pt-4">
        {feature === 'asking' && (
          <p className="rounded-3xl border border-slate-100 bg-white p-4 text-sm text-slate-500 shadow-sm" role="status">Yüklənir…</p>
        )}
        {off && (
          <p className="rounded-3xl border border-slate-100 bg-white p-4 text-slate-700 shadow-sm" role="status">
            Ziyarət qeydi şirkətiniz üçün aktiv deyil.
          </p>
        )}

        {ready && !online && step.kind !== 'done' && (
          <p className="rounded-2xl bg-amber-50 p-3 text-sm text-amber-900 ring-1 ring-amber-200" role="status">
            İnternet yoxdur. Ziyarəti yenə qeyd edə bilərsiniz — telefonda saxlanılacaq və bağlantı olanda göndəriləcək.
          </p>
        )}

        {ready && (
          <section className="flex flex-col gap-3 rounded-3xl border border-slate-100 bg-white p-4 shadow-sm" aria-live="polite">
            {step.kind === 'idle' && (
              <>
                <h2 className="text-base font-bold text-slate-900">Ziyarəti qeyd edin</h2>
                <p className="text-sm text-slate-600">
                  Olduğunuz yer və selfiniz bir dəfə qeyd olunur. Tətbiq sizi izləmir.
                </p>
                <button type="button" onClick={() => void start()}
                  className="flex min-h-12 items-center justify-center gap-2 rounded-2xl bg-slate-900 px-4 font-semibold text-white active:bg-slate-800">
                  <IconMapPin className="h-5 w-5" />
                  Ziyarəti qeyd et
                </button>
              </>
            )}

            {step.kind === 'locating' && (
              <div className="flex flex-col items-center gap-2 py-6 text-center" role="status">
                <span className="h-8 w-8 animate-spin rounded-full border-4 border-slate-200 border-t-slate-700" aria-hidden />
                <p className="font-semibold text-slate-900">Yeriniz təyin olunur…</p>
                {step.secondsLeft != null && <p className="text-sm text-slate-500">{step.secondsLeft} san.</p>}
              </div>
            )}

            {step.kind === 'gpsFailed' && (
              <div className="flex justify-center">
                <GpsHelp kind={step.geo} onRetry={() => void start()} />
              </div>
            )}

            {step.kind === 'camera' && (
              <div className="flex flex-col gap-3">
                {retake && (
                  <p className="rounded-2xl bg-red-50 p-3 text-sm text-red-800 ring-1 ring-red-200" role="alert">{retake}</p>
                )}
                <div className="relative mx-auto aspect-[3/4] w-full max-w-xs overflow-hidden rounded-3xl bg-slate-900">
                  <video ref={videoRef} playsInline muted autoPlay className="h-full w-full -scale-x-100 object-cover" />
                  <div className="pointer-events-none absolute inset-[12%] rounded-[50%] border-2 border-white/70" aria-hidden />
                </div>
                <p className="text-center text-sm text-slate-600">Üzünüz çərçivədə aydın görünsün.</p>
                <button type="button" onClick={capture}
                  className="flex min-h-12 items-center justify-center gap-2 rounded-2xl bg-slate-900 px-4 font-semibold text-white active:bg-slate-800">
                  <IconCamera className="h-5 w-5" />
                  Şəkil çək
                </button>
                <button type="button" onClick={reset} className="min-h-11 rounded-2xl px-4 text-sm font-semibold text-slate-600">
                  Ləğv et
                </button>
              </div>
            )}

            {step.kind === 'cameraFailed' && (
              <div className="flex justify-center">
                <CameraHelp kind={step.cam} onRetry={() => setStep({ kind: 'camera' })} />
              </div>
            )}

            {(step.kind === 'review' || step.kind === 'sending') && (
              <div className="flex flex-col gap-3">
                <img src={step.photo} alt="Çəkdiyiniz selfi" className="mx-auto aspect-[3/4] w-40 rounded-2xl object-cover" />
                {fix && (
                  <p className={`text-center text-sm ${lowAccuracy ? 'text-amber-800' : 'text-slate-600'}`}>
                    {fix.accuracy != null ? `Yer dəqiqliyi: ±${fix.accuracy} m` : 'Yer dəqiqliyi bilinmir'}
                    {lowAccuracy && ' — ziyarət qeyd olunacaq, rəhbər bunu görəcək.'}
                  </p>
                )}
                <label className="flex flex-col gap-1 text-sm font-semibold text-slate-700">
                  Qeyd (istəyə görə)
                  <textarea
                    value={note}
                    onChange={(e) => setNote(e.target.value)}
                    rows={3}
                    maxLength={NOTE_MAX}
                    disabled={step.kind === 'sending'}
                    placeholder="Məs.: müştərinin adı, ziyarətin məqsədi"
                    className="rounded-2xl border border-slate-200 p-3 text-base font-normal text-slate-900"
                  />
                  <span className="self-end text-xs font-normal text-slate-500">{note.length}/{NOTE_MAX}</span>
                </label>
                {sendError && (
                  <p className="rounded-2xl bg-red-50 p-3 text-sm text-red-800 ring-1 ring-red-200" role="alert">{sendError}</p>
                )}
                <button type="button" disabled={step.kind === 'sending'} onClick={() => void send(step.photo)}
                  className="min-h-12 rounded-2xl bg-slate-900 px-4 font-semibold text-white active:bg-slate-800 disabled:opacity-60">
                  {step.kind === 'sending' ? 'Göndərilir…' : 'Göndər'}
                </button>
                <button type="button" disabled={step.kind === 'sending'} onClick={() => setStep({ kind: 'camera' })}
                  className="min-h-11 rounded-2xl px-4 text-sm font-semibold text-slate-600 disabled:opacity-60">
                  Yenidən çək
                </button>
              </div>
            )}

            {step.kind === 'done' && (
              <div className="flex flex-col gap-3" role="status">
                <p className={`rounded-2xl p-3 text-sm ring-1 ${step.result === 'queued' || step.result === 'held'
                  ? 'bg-amber-50 text-amber-900 ring-amber-200' : 'bg-emerald-50 text-emerald-900 ring-emerald-200'}`}>
                  {DONE_TEXT[step.result]}
                </p>
                <button type="button" onClick={reset}
                  className="min-h-12 rounded-2xl bg-slate-900 px-4 font-semibold text-white active:bg-slate-800">
                  Bağla
                </button>
              </div>
            )}

            {step.kind === 'final' && (
              <div className="flex flex-col gap-3">
                <p className="rounded-2xl bg-red-50 p-3 text-sm text-red-800 ring-1 ring-red-200" role="alert">{refusalText(step.code)}</p>
                <button type="button" onClick={reset} className="min-h-12 rounded-2xl bg-slate-100 px-4 font-semibold text-slate-800">
                  Bağla
                </button>
              </div>
            )}
          </section>
        )}

        {ready && (
          <section className="flex flex-col gap-2">
            <h2 className="px-1 text-sm font-bold text-slate-700">Son ziyarətlərim</h2>

            {waiting.map((w) => (
              <article key={w.body.clientVisitId}
                className="flex flex-col gap-1 rounded-2xl border border-slate-100 bg-white p-3 shadow-sm">
                <div className="flex items-center justify-between gap-2">
                  <span className="text-sm font-semibold text-slate-900">{fmtDateTime(w.body.capturedAtUtc)}</span>
                  <span className={`rounded-full px-2 py-0.5 text-xs font-semibold ring-1 ${w.refused
                    ? 'bg-red-50 text-red-700 ring-red-200' : 'bg-amber-50 text-amber-800 ring-amber-200'}`}>
                    {w.refused ? 'Qəbul olunmadı' : 'Telefonda gözləyir'}
                  </span>
                </div>
                {w.body.note && <p className="text-sm text-slate-600">{w.body.note}</p>}
                {w.refused ? (
                  <div className="flex items-center justify-between gap-2">
                    <p className="text-xs text-red-700">{refusalText(w.refused.code)}</p>
                    <button type="button" onClick={() => void closeRefused(w.body.clientVisitId)}
                      className="min-h-9 shrink-0 rounded-xl bg-slate-100 px-3 text-xs font-semibold text-slate-700">
                      Bağla
                    </button>
                  </div>
                ) : (
                  <p className="text-xs text-slate-500">Özü yenidən göndəriləcək.</p>
                )}
              </article>
            ))}

            {loadFailed && (
              <div className="flex items-center justify-between gap-2 rounded-2xl bg-white p-3 text-sm text-slate-700 shadow-sm">
                <span>Siyahı yüklənmədi.</span>
                <button type="button" onClick={() => void load()} className="min-h-9 rounded-xl bg-slate-100 px-3 font-semibold">
                  Yenidən yüklə
                </button>
              </div>
            )}
            {items === null && !loadFailed && <p className="px-1 text-sm text-slate-500">Yüklənir…</p>}
            {items?.length === 0 && waiting.length === 0 && <p className="px-1 text-sm text-slate-500">Hələ ziyarət yoxdur.</p>}

            {items?.map((v) => (
              <article key={v.id} className="flex flex-col gap-1 rounded-2xl border border-slate-100 bg-white p-3 shadow-sm">
                <div className="flex items-center justify-between gap-2">
                  <span className="text-sm font-semibold text-slate-900">{fmtDateTime(v.visitedAtUtc)}</span>
                  <span className={`rounded-full px-2 py-0.5 text-xs font-semibold ring-1 ${CHIP[v.status]}`}>
                    {STATUS_LABEL[v.status]}
                  </span>
                </div>
                {v.note && <p className="text-sm text-slate-600">{v.note}</p>}
                {(v.wasOffline || v.lowAccuracy) && (
                  <div className="flex flex-wrap gap-1.5 text-xs text-slate-500">
                    {v.wasOffline && <span className="rounded-full bg-slate-100 px-2 py-0.5">İnternetsiz qeyd olunub</span>}
                    {v.lowAccuracy && <span className="rounded-full bg-slate-100 px-2 py-0.5">Yer dəqiq deyil</span>}
                  </div>
                )}
                {v.status === 'Rejected' && v.reviewNote && (
                  <p className="text-xs text-red-700">Rəhbərin qeydi: {v.reviewNote}</p>
                )}
              </article>
            ))}
          </section>
        )}
      </main>
    </div>
  )
}
