import { useCallback, useEffect, useRef, useState } from 'react'
import { Link, useNavigate } from 'react-router-dom'
// html5-qrcode itself is imported dynamically (see loadScanner) so its ~150 kB (gzipped) of QR-decoder
// code stays OUT of the eager bundle every employee downloads to reach Login/Home. It is prefetched
// the moment ScanPage mounts, so by the time the camera opens (after the device + GPS checks) it is
// already in hand, and the service worker caches it after the first scan.
import { ScanCamera, type CameraState, type QrScannerCtor } from '../lib/scanCamera'
import { logCamera } from '../lib/cameraLog'
import { apiRequest } from '../api/client'
import {
  getMyToday,
  getMyDeviceStatus,
  type AttendanceRecord,
} from '../api/attendance'
import { reportFailure, flushFailures } from '../lib/scanFailures'
import { successFeedback, errorFeedback, savedFeedback, primeFeedbackOnGesture } from '../lib/feedback'
import { sendOwnQueueFirst } from '../lib/offlineSync'
import { handOverLeftScan, noteLeftScanSending } from '../lib/leftScan'
import { mockLocationNow } from '../lib/mockLocation'
import { lastServerTime } from '../lib/serverClock'
import { getDeviceFingerprint } from '../lib/device'
import { deviceRefusalCopy } from '../lib/deviceRefusal'
import { shouldShowPushGate } from '../lib/push'
import { enqueueScan, isServerUnavailable, scansFor, type QueuedScan } from '../lib/offlineQueue'
import { mayPassOutsideFence, qrlessRoute, recallFence, recallFreeHours, recallQrless, rememberFence, rememberFreeHours, rememberQrless } from '../lib/qrless'
import { decodeJwt } from '../lib/jwt'
import { ForeignQrDetector, looksLikeQrToken, qrLocationId } from '../lib/qrShape'
import { companyDate, dayRules, nightMayOpenAfterExit, nightMayOpenNow, openAfterQueuedExit, todayStr, withPendingScans, type DayFacts, type TodayState } from '../lib/att'
import { useAppUpdate } from '../lib/useAppUpdate'
import { mayReloadOnce } from '../lib/staleBundle'
import { holdReloads, reloadOnceForChunks, reloadPageNow, reloadsHeld } from '../lib/chunkLoad'
import { loadScannerModule } from '../lib/scannerModule'
import { knownDayFacts, knownToday, rememberCheckOut, rememberRecords, rememberShift, rememberToday } from '../lib/todayCache'
import { DOUBLE_TAP_MS, isEarlyCheckOut } from '../lib/earlyCheckOut'
import { COMPANY_FEATURE, companyFeatureOn, useCompanyFeature } from '../lib/companyFeatures'
import { getToken } from '../api/client'
import { PushEnablePrompt } from '../components/PushEnablePrompt'
import { PushGate } from '../components/PushGate'
import { ScanChecklist, type ScanChecks } from '../components/ScanChecklist'
import {
  distanceMeters, FAILURE_REASON, firstPosition, getPosition, insideFence, looksApproximate, PERMISSION_ANSWER_MS,
  permissionState, POOR_ACCURACY_METERS, POSITION_BUDGET_MS, POSITION_MAX_AGE_MS,
  type AcceptFix, type Fence, type GeoFailKind, type GeoResult,
} from '../lib/geo'
import { isNativeApp } from '../lib/host'
import { countSelfieIntro, needsSelfieIntro } from '../lib/selfieIntro'
import { readTimingSwitch, timingEnabled, timingHas, timingMark, timingNote, timingReset, timingSave, timingSend } from '../lib/scanTiming'
import { ScanTimingPanel } from '../components/ScanTimingPanel'
import { PreciseLocationHelp } from '../components/PreciseLocationHelp'
import { GpsHelp } from '../components/GpsHelp'
import { CameraHelp, cameraFailKind, CAMERA_FAIL_REASON, type CameraFailKind } from '../components/CameraHelp'
import { PhotoIntro } from '../components/PhotoIntro'
import { checkForFace } from '../lib/faceCheck'
import { getMyProfile, todayAnswered, whyUnreachable, type MyProfile } from '../api/attendance'
import { fmtDateTime, fmtTime } from '../lib/format'
import { checkOutCardText, formatDuration } from '../lib/checkOutCard'

type Card = {
  /** `pending`: kept on the phone, not yet heard by the server — never the green of a recorded scan (P0-3). */
  tone: 'green' | 'red' | 'yellow' | 'pending'
  title: string
  detail?: string
  /** Quiet second line: what happens next, when the employee needs to know. */
  note?: string
  /** Prominent notice pill (e.g. "Gecikdiniz" / "Tez çıxdınız") — informational, no action. */
  warn?: string
  /** Nothing left to do here. Offering "scan again" after a successful check-in is what made people
   *  scan a second time and land on TooSoonToCheckOut — so success only ever offers "close". */
  final?: boolean
  /** The check-in selfie, shown back to the employee — the capture is disclosed, not covert. */
  photo?: string
  /** What the photo is, for a screen reader: «Giriş şəkli» unless said otherwise (the exit's, «Çıxış şəkli»). */
  photoLabel?: string
  showDeviceChangeLink?: boolean
  /** What the retry button says. Defaults to «Yenidən skan et»; a QR-less check-in has no poster to
   *  scan, and telling somebody to scan again sends them looking for one. */
  retryLabel?: string
  /** Past days left open (checked in, never out). Shown as the running COST of forgetting to scan
   *  out — those days count as zero hours. Information only: nothing is auto-closed, nothing asked. */
  openDays?: number
  /** Offer to switch the checkout reminder on right here (check-in only). */
  offerPush?: boolean
}
type Phase = 'scanning' | 'intro' | 'photo' | 'recheck' | 'confirmOut' | 'confirmLong' | 'processing' | 'done'

// The employee reads what is about to happen before the front camera opens. Auto-advances so a
// hesitant person cannot block the queue by never tapping "Hazıram".
const INTRO_MS = 6000

// How long the front-camera preview stays up after the first real frame. It has to outlast reading
// the words on screen and settling into position — at 1.2s the shot was taken before people had even
// looked up. A ring and a seconds counter run alongside so nobody is surprised. There is still no
// shutter button to press: the photo is taken automatically at zero. 5s felt too long in daily use;
// 2s is the deliberate trade-off — long enough to look up, short enough not to hold the queue.
const PHOTO_HOLD_MS = 1_500
// Keep the middle of the frame. The person holding the phone is centred; the queue behind them is
// not, and full-frame captures kept picking up two and three faces.
// A face-shaped (portrait) crop + output, matching the oval preview the employee sees.
// Tight (was 0.92): zoom into the face so it fills the photo instead of a small, far figure. The
// preview video is scaled by SELFIE_PREVIEW_ZOOM to show roughly the same framing (WYSIWYG); the crop
// is kept a touch tighter than the preview so no bystander the employee didn't see slips in.
const PHOTO_CROP = 0.68
const SELFIE_PREVIEW_ZOOM = 1.4
const PHOTO_W = 420
const PHOTO_H = 540
// The scan is pointless without a position, so we settle this before the camera ever opens.
type GeoState = { kind: 'checking' } | { kind: 'ready'; accuracy: number } | { kind: 'failed'; fail: GeoFailKind }
type TodayInfo =
  | { kind: 'loading' }
  /** `again` — part of today is already worked and closed; the server says the next scan opens
   *  another stretch (back from a field visit, or a split shift's second window). */
  /** `unknown` — no signal and nothing remembered: the phone does not know whether they are checked
   *  in, and must not say «hələ giriş etməmisiniz» (see lib/todayCache). */
  /** `lastOut` — the exit that finished the last stretch, still on the phone; this scan begins the next one. */
  | { kind: 'none'; again?: boolean; unknown?: 'offline' | 'server'; lastOut?: string }
  /** `pending` — this step is a scan still waiting on the phone, not yet on the server.
   *  `night` — last night's stretch, still open: this scan is its check-out (lib/att, dayRules). */
  | { kind: 'in-progress'; checkInAtUtc: string; pending?: boolean; night?: boolean }
  | { kind: 'completed'; checkInAtUtc: string; checkOutAtUtc: string; pending?: boolean }

const READER_ID = 'reader'

// Load the QR library on demand, once. Kicked off at mount (in parallel with the device + GPS checks)
// so it's ready before the camera opens, and awaited at the actual point of use as a safety net. The
// promise is cached so repeated scans never re-fetch. Failure to load surfaces as a normal camera
// error, exactly like a getUserMedia failure would.
//
// A FAILED load is not cached. It used to be: the rejected promise stayed in this variable, so every
// retry re-read the same rejection without touching the network — one worker, 23.09, three
// «Skan proqramı yüklənmədi» in ten minutes and a check-out his admin had to type in by hand.
// The same loader as the idle prefetch's, and its file is asked for again twice before it counts as failed (N3).
const loadScanner = loadScannerModule

/**
 * The scanner, told that it is looking for a QR code and nothing else.
 *
 * Left to itself html5-qrcode tries every format it knows on every frame — a dozen kinds of shop
 * barcode before and after the QR. The poster is a QR code; on an
 * old phone the other formats are most of the work the decoder does, ten times a second, on the same
 * thread that draws the screen.
 */
let qrOnlyScanner: QrScannerCtor | null = null
async function loadQrScanner(): Promise<{ Html5Qrcode: QrScannerCtor }> {
  const lib = await loadScanner()
  qrOnlyScanner ??= function (elementId: string, config: { verbose: boolean }) {
    return new lib.Html5Qrcode(elementId, { ...config, formatsToSupport: [lib.Html5QrcodeSupportedFormats.QR_CODE] })
  } as unknown as QrScannerCtor
  return { Html5Qrcode: qrOnlyScanner }
}

/** How long the answers asked for while the page was still loading stay usable by the first checklist. */
const EARLY_CHECKS_MAX_AGE_MS = 20_000
/** Home asked the server about today this recently: its answer is used instead of asking again. */
const FRESH_TODAY_MS = 10_000
/**
 * Older than that, the server is asked — but with today's answer on the phone, the opening screen waits for it no
 * longer than this (P2-5). On a good line the server answers well inside it; on a weak one it used to cost up to 8 s
 * of an unready screen, to be told what the phone already knew.
 */
const TODAY_PATIENCE_MS = 1_500
/** A refreshed position this new is not asked for a second time. */
const REFRESH_REUSE_MS = 10_000
const FRONT_CAMERA: MediaStreamConstraints = { video: { facingMode: 'user' }, audio: false }
/**
 * How long after the QR camera is released the front one is asked for. A phone needs a moment to
 * finish closing one camera before it will open another, and an old one needs longer; this is no
 * sooner than a quick tap on «Hazıram» always asked for it, so the phone is never pushed harder
 * than it already was.
 */
const SELFIE_WARM_DELAY_MS = 350
/**
 * How long a live scan waits for this person's own queued scans to go first (sendOwnQueueFirst). Normally the queue
 * is empty and this is one local read; it is a cap, not a pause.
 */
const QUEUE_FIRST_MS = 8_000
/** What a wait answers with when the screen was closed before it ended (see orLeft). */
const LEFT = Symbol('left')

function releaseStream(stream: MediaStream | null | undefined): void {
  try {
    stream?.getTracks().forEach((t) => t.stop())
  } catch {
    /* already gone */
  }
}

/** The device answer, bounded: advisory, so a slow one passes rather than holding the checklist. */
function askDevice() {
  return Promise.race([
    getMyDeviceStatus(getDeviceFingerprint()).catch(() => null),
    delay(3000).then(() => null),
  ])
}
type DeviceAnswer = Awaited<ReturnType<typeof askDevice>>

/** May this page open a camera without the phone asking the person anything? */
async function cameraAllowed(): Promise<boolean> {
  try {
    const status = await Promise.race([
      navigator.permissions.query({ name: 'camera' as PermissionName }),
      delay(PERMISSION_ANSWER_MS).then(() => null),
    ])
    return status?.state === 'granted'
  } catch {
    // The browser will not say (Firefox, older Safari): then the camera waits for the checklist.
    return false
  }
}

/**
 * Does the phone remember a day on which a scan is still to be made, with no question standing in
 * front of it? Then the checklist can go up the moment the screen opens — its checks really have
 * begun — instead of an empty page until the server has said what today looks like.
 */
function scanExpected(sub: string | null): boolean {
  const known = knownToday(sub)
  if (!known) return false
  const day = recordToTodayInfo(known.record ?? undefined)
  return day.kind !== 'completed' && !(day.kind === 'none' && shouldShowPushGate())
}

/** Seconds left of the GPS wait at which the checklist starts saying what can be done about it. */
const GEO_HELP_LEFT = 33

/**
 * When the checklist gives up on its own checks. After everything they may legitimately take — it was
 * a number of its own once (25 s), the GPS wait outgrew it, and people were left with an empty screen
 * for half a minute (see POSITION_BUDGET_MS). Derived now, so the two cannot drift apart again.
 */
const CHECKS_FAILSAFE_MS = POSITION_BUDGET_MS + 20_000

/**
 * The checklist's «this coarse fix will do»: the point is already inside the person's OWN branch.
 *
 * Only their own. The checklist also decides by place whether there is a poster to scan at all
 * (qrlessRoute), and a coarse point that falls on a neighbouring branch would send somebody with no
 * poster to a camera. Anywhere else the phone still gets its full time to refine.
 */
function acceptOwnBranch(device: Promise<DeviceAnswer>): Promise<AcceptFix | null> {
  return device.then((dev) => {
    const own = dev && dev.status === 200 && dev.data && 'location' in dev.data ? dev.data.location : null
    return own ? (coords: GeolocationCoordinates) => insideFence(coords, own) : null
  })
}

/**
 * Resolves once the browser has painted what is on screen now: a frame, then a task after it. Bounded, because a page
 * in the background is given no frames at all.
 */
function afterPaint(): Promise<void> {
  return new Promise((resolve) => {
    const timer = setTimeout(resolve, 100)
    requestAnimationFrame(() => setTimeout(() => { clearTimeout(timer); resolve() }, 0))
  })
}

/** «The camera is busy» — still held by the QR reader, or by the phone closing it. Worth asking again. */
function cameraBusy(err: unknown): boolean {
  const name = (err as { name?: string } | null)?.name
  return name === 'NotReadableError' || name === 'AbortError' || name === 'TrackStartError'
}

/**
 * The pauses before each new ask while the front camera is busy: 2.4 s more in all, and only on a phone that said
 * «busy» — everywhere else the first ask answers and this costs nothing.
 */
const FRONT_CAMERA_RETRY_MS = [400, 800, 1200]

/**
 * The front camera, asked for again while the phone says it is busy. With the intro card skipped there is no pause
 * between letting the QR camera go and opening this one, and an old phone may still be closing the first. One retry
 * after 600 ms was all it had (audit 03.12.2026, P1-9): a phone slower than that sent its check-in with no photo, and
 * nobody was told. Stops asking the moment it is no longer wanted — the screen was closed.
 */
async function openFrontCamera(stillWanted: () => boolean): Promise<MediaStream> {
  for (let attempt = 0; ; attempt++) {
    try {
      return await navigator.mediaDevices.getUserMedia(FRONT_CAMERA)
    } catch (err) {
      if (!cameraBusy(err) || attempt >= FRONT_CAMERA_RETRY_MS.length) throw err
      await delay(FRONT_CAMERA_RETRY_MS[attempt]!)
      if (!stillWanted()) throw err
    }
  }
}

/**
 * How long the front camera may take to answer at all. Some phones never do: getUserMedia neither opens nor fails,
 * and the check-in sat on «Kamera hazırlanır…» for good — nothing sent, nothing reported (audit 03.12.2026, P2-3).
 * Past this the check-in goes without its photo, as it does for any camera that fails, and says why.
 */
const FRONT_CAMERA_TIMEOUT_MS = 8_000
/** What a wait answers with when the camera ran out of FRONT_CAMERA_TIMEOUT_MS. */
const TIMED_OUT: unique symbol = Symbol('timed-out')

/** Resolves with TIMED_OUT after `ms` — the other half of a race against a camera that may never answer. */
function timeoutFor(ms: number): Promise<typeof TIMED_OUT> {
  return delay(ms).then(() => TIMED_OUT)
}

/**
 * How long the selfie preview's `play()` may take to answer. It answers once the stream shows a picture, so a front
 * camera that opens and never sends a frame left it pending for good: the check-in stood on the photo screen and was
 * never sent (audit P2-g). The frame wait right after says whether there is a picture; without one the check-in goes
 * without a photo, as it does for any camera that fails.
 */
const PLAY_ANSWER_MS = 2_500

/** The preview started, or given up on after PLAY_ANSWER_MS. Never rejects. */
function playPreview(video: HTMLVideoElement): Promise<unknown> {
  return Promise.race([video.play().catch(() => {}), delay(PLAY_ANSWER_MS)])
}

/** Why a check-in that wanted a photo went without one — for the scan's telemetry (P1-5, P1-9, P2-3). */
type NoPhotoReason = 'left' | 'unsupported' | 'busy' | 'denied' | 'notfound' | 'noframe' | 'timeout' | 'error'

function noPhotoReasonOf(err: unknown): NoPhotoReason {
  if (cameraBusy(err)) return 'busy'
  const name = (err as { name?: string } | null)?.name
  if (name === 'CameraTimeout') return 'timeout'
  if (name === 'NotAllowedError' || name === 'SecurityError') return 'denied'
  if (name === 'NotFoundError' || name === 'OverconstrainedError') return 'notfound'
  return 'error'
}

/**
 * The commonest reason that chunk cannot be fetched: this page has been open since before a deploy,
 * and the file it is asking for no longer exists under that name. The bundle running here is stale —
 * so fetch the new one. Once per build per tab, and only from the scan screen's idle state, where
 * there is nothing in flight to lose.
 *
 * Returns true when a reload was started, so the caller can stop rather than paint an error the
 * employee cannot act on («no amount of permission-fixing helps» — it is our deploy, not their phone).
 */
function reloadForStaleBundle(): boolean {
  // The one reload a build gets for a file that will not load — shared with the routes' (lib/chunkLoad), and never
  // during a scan.
  return reloadOnceForChunks()
}

export function ScanPage() {
  const navigate = useNavigate()
  // The QR camera — start, stop, retries, and what happens when the phone takes it away. All of it
  // lives in lib/scanCamera; this page says when it wants the camera and listens to what became of it.
  const cameraRef = useRef<ScanCamera | null>(null)
  // Photo audit: a hidden <video> we briefly attach the front camera to — on demand, AFTER the QR
  // (back) camera is released, since iOS Safari allows only one camera at a time — to grab a single
  // silent selfie frame at check-in. Best-effort: if the front camera is unavailable we skip the
  // photo and the check-in proceeds unaffected.
  const selfieVideoRef = useRef<HTMLVideoElement | null>(null)
  const busyRef = useRef(false)
  // Camera-noise filter — see lib/qrShape.ts. The detector lives in a ref because it is per
  // camera session, not per render; `foreignQr` is the one bit the UI needs.
  const foreignRef = useRef(new ForeignQrDetector())
  const [foreignQr, setForeignQr] = useState(false)
  // True while this page is mounted — the camera reports on its own schedule (back from the
  // background, a late answer from the browser), and a report after "Bağla" has nobody to tell.
  const mountedRef = useRef(true)
  // Settles the moment the screen is closed — «Bağla», the back button, anything that takes it away. A scan already
  // past its poster goes on from there (owner's decision, 04.12.2026: closing does not cancel it), but without what
  // only the screen could do: no camera is opened, no photo is taken and no question is asked once the person has
  // gone. The selfie used to be taken of whatever was in front of the phone after they had left (audit 03.12.2026,
  // P0-1). Made anew on every mount, as mountedRef is set.
  const leftRef = useRef<Promise<typeof LEFT> | null>(null)
  // A scan between its poster and its card. Closed then, the card goes to the home screen (lib/leftScan).
  const flowRef = useRef(false)
  // The check-in photo of the scan under way: wanted and not yet taken, taken, or failed while the screen was open.
  // Only 'wanted' at the end means it was the closing of the screen that cost the photo.
  const photoRef = useRef<'wanted' | 'taken' | 'failed' | null>(null)
  // Why the last selfie attempt came back empty (null when it did not) — see captureSelfie.
  const noPhotoRef = useRef<NoPhotoReason | null>(null)
  // The selfie on screen is the exit's («çıxış selfisi»), not the arrival's — only the words around the preview change.
  const [exitSelfie, setExitSelfie] = useState(false)
  // «Çıxış selfisi»: the company's own switch (TenantFeatures.ExitFaceCheck), as this phone last heard it.
  const exitFaceCheck = useCompanyFeature(COMPANY_FEATURE.ExitFaceCheck)
  // Stops the checklist's GPS watches when the screen closes (P2-16). The background request for a scan's own
  // position has its own: it is stopped only when no scan is under way — a closed screen still sends its scan.
  const geoStopRef = useRef<AbortController | null>(null)
  const refreshStopRef = useRef<AbortController | null>(null)
  // Which runChecks is the current one. An older run that was overtaken must not take the checklist
  // down from under the newer one.
  const checksRunRef = useRef(0)
  // The device answer and the position, asked for the moment the screen opens rather than once
  // today's status is known: neither depends on it — only the camera does — and waiting for one
  // round trip before starting the next is time the employee spends looking at a checklist. Used by
  // the FIRST checklist only, and only while still recent (EARLY_CHECKS_MAX_AGE_MS).
  const earlyRef = useRef<{
    at: number
    device: ReturnType<typeof askDevice>
    /** Null when asking would have shown a permission prompt: that question belongs to the checklist. */
    position: Promise<GeoResult | null>
    /** Where this request's countdown goes, once there is a checklist to show it on. */
    onLeft: ((secondsLeft: number) => void) | null
  } | null>(null)
  // A new position, asked for while the QR is being aimed at and the selfie taken, so that sending the
  // scan does not start with a second wait for the satellites. See positionForScan.
  const refreshRef = useRef<{ result: Promise<GeoResult>; value: GeoResult | null } | null>(null)
  // The front camera, opened while the intro is still being read. Held here only until captureSelfie
  // takes it over — or the screen closes first, and the cleanup below releases it.
  const selfieWarmRef = useRef<Promise<MediaStream | null> | null>(null)
  // The QR camera, started while the checks are still running (openCameraEarly). A promise, so the
  // first checklist waits for exactly that start instead of making a second one. Resolves null when
  // the camera was not started early.
  const earlyCameraRef = useRef<Promise<CameraState | null> | null>(null)
  // Cleared the moment the screen has something other than a camera to show: an early start that has
  // not happened yet then never does.
  const earlyCameraWantedRef = useRef(true)
  // False until the checklist has passed the location step. The camera may be looking before that;
  // a poster it reads then is not acted on — the next frame, a tenth of a second later, is.
  const checksPassedRef = useRef(false)
  // True while a scan result is on screen — keeps the today-status reload (which flips today.kind)
  // from re-running the camera effect and wiping the result message. Cleared when scanning restarts.
  const scanDoneRef = useRef(false)
  // Notification gate. 'undecided' until today's status is known — only then can we tell a check-IN
  // (where the ask belongs) from a check-OUT (where it is pure friction). Rationed further by
  // shouldShowPushGate: once a day, and only for the first few days.
  const [pushGate, setPushGate] = useState<'undecided' | 'show' | 'skip'>('undecided')
  const [phase, setPhase] = useState<Phase>('scanning')
  const [cameraError, setCameraError] = useState<CameraFailKind | null>(null)
  // The browser was asked for the camera and has not answered. Usually a permission prompt the
  // employee is still reading — so the reader stays up and that same request stays wanted — but a
  // screen that says nothing while nothing happens is what this state exists to end.
  const [cameraSlow, setCameraSlow] = useState(false)
  // The camera is being opened and there is no picture yet. On a first open the checklist covers
  // this; when the camera is brought back by itself (the app returned from the background) nothing
  // does, and an empty reader with no word under it is exactly what a broken camera looks like.
  const [cameraOpening, setCameraOpening] = useState(false)
  // The reader is laid out beneath the checklist, so a camera opened early has somewhere to attach.
  const [cameraEarly, setCameraEarly] = useState(false)
  // «Ölçmə rejimi» (lib/scanTiming): read once, when the screen opens.
  const [timingOn, setTimingOn] = useState(false)
  // Torch (flashlight) — only some phones/browsers expose it on the back camera. `torchAvailable`
  // gates the button so it never shows where it can't work (iOS Safari, most laptops); `torchOn`
  // tracks its state. For a gardener scanning a poster at 08:00 in winter dark this is the difference
  // between a scan and a phone call.
  const [torchAvailable, setTorchAvailable] = useState(false)
  const [torchOn, setTorchOn] = useState(false)
  const [result, setResult] = useState<Card | null>(null)
  const [today, setTodayState] = useState<TodayInfo>({ kind: 'loading' })
  // «Yenə skan et» on a finished day (08.12.2026, round 2 — no real scan lost in silence): the person says they came back,
  // the scan goes to the server, which opens a stretch by its rules or keeps the scan for a person. Once asked for, a
  // later answer that the day is finished must not shut the camera under them.
  const scanAnywayRef = useRef(false)
  const setToday = useCallback((info: TodayInfo) => {
    setTodayState(scanAnywayRef.current && info.kind === 'completed' ? { kind: 'none', again: true } : info)
  }, [])
  // Read by the scan itself: the camera callback is created once per camera session, and the day it
  // decides by must be the current one, not the one it was born with.
  const todayRef = useRef<TodayInfo>(today)
  todayRef.current = today
  // Set when `today` came from the phone's memory because the server could not be reached — the
  // moment the server last said it. Null when it is live.
  const [todayAsOf, setTodayAsOf] = useState<number | null>(null)
  // «Siz artıq işdəsiniz — çıxırsınız?» — the check-in time it is asking about, while it is asked.
  const [earlyOutCheckIn, setEarlyOutCheckIn] = useState<string | null>(null)
  // «Elastik qrafik»: the exit closes this SESSION, not the day — another may start in a few minutes.
  const [earlyOutFlexible, setEarlyOutFlexible] = useState(false)
  const earlyOutChoiceRef = useRef<((leaving: boolean) => void) | null>(null)
  // «Elastik qrafik»: a session open long enough that this tap may end it or follow a forgotten check-out.
  const [longAsk, setLongAsk] = useState<{ checkIn: string; hours: number; sameDay: boolean } | null>(null)
  const longChoiceRef = useRef<((answer: 'close' | 'new' | null) => void) | null>(null)
  const [geo, setGeo] = useState<GeoState>({ kind: 'checking' })
  // Seconds left on the GPS wait, shown on the checklist. Only appears once the fix is taking long
  // enough to be worth explaining — a countdown that starts at 45 makes a two-second check look slow.
  const [geoWait, setGeoWait] = useState<number | null>(null)
  // The visible pre-scan verification (device → location → camera). An overlay while it runs.
  // Starts false: runChecks turns it on the moment the checks really begin. It used to start true, so
  // any wait before that (today's status loading, the notification gate) showed a checklist with three
  // dead rows and no progress — which reads as a frozen app.
  const [verifying, setVerifying] = useState(false)
  const [checks, setChecks] = useState<ScanChecks>({ device: 'idle', location: 'idle', camera: 'idle' })
  // Set when the geofence pre-check finds the employee outside their workplace radius — surfaced
  // before scanning (with a "scan anyway" escape, since the QR's own location is the final word).
  const [radiusFail, setRadiusFail] = useState<{ distance: number; name: string } | null>(null)
  // Which company branch the phone is standing at, once the pre-check has found one. Named so the
  // screen can say «Nərimanov Ofis filialındasınız» — the sentence that tells somebody sent to
  // another site that scanning here is fine.
  const [atBranch, setAtBranch] = useState<string | null>(null)
  // A QR-less branch, fence passed: the screen STOPS here and waits for a tap. Auto-navigate from home
  // plus an intro that advances by itself plus an auto-captured selfie would otherwise record a
  // check-in that nobody chose — open the app in the yard forty minutes early to read an announcement,
  // and you have arrived. At a poster the deliberate act is aiming the camera; this button is its
  // equivalent. `me` is carried with it because the profile state may not have rendered yet.
  const [qrlessReady, setQrlessReady] = useState<
    { me: MyProfile | null; branch: string | null; outside?: boolean } | null
  >(null)
  // The branch's wall is down and the phone is outside it. NOT a refusal — the scan will be recorded
  // and the position written down — but the distance is still said out loud, because a screen that
  // knows somebody is 2.7 km from their branch and shows them nothing would be lying to them in the
  // other direction.
  const [measuredAway, setMeasuredAway] = useState<{ name: string; distance: number } | null>(null)
  // Neither the profile nor the phone's memory of it answered in time: the camera opens (the default
  // every scan has ever had), and one line under it says why a person with no poster sees one.
  const [branchUnknown, setBranchUnknown] = useState(false)
  // True once the front camera is actually producing frames, so the preview says "look at the
  // camera" rather than showing a black circle while it warms up.
  const [photoLive, setPhotoLive] = useState(false)
  // Set when the phone found no face in the selfie. The check-in still goes through — this only
  // offers a retake, because a camera that refuses to record attendance costs someone a day's pay.
  const [profile, setProfile] = useState<MyProfile | null>(null)
  // Read by the scan itself, like todayRef: the camera's callback is made before the profile has
  // arrived, and the one it was made with is the one that does not know about photo exemptions.
  const profileRef = useRef<MyProfile | null>(profile)
  profileRef.current = profile
  // The branches of the last checklist — which fence the scan about to be sent will be judged by.
  const fencesRef = useRef<{ own: Fence | null; all: (Fence & { id?: string })[] }>({ own: null, all: [] })
  // A newer build is published. AutoUpdater (App.tsx) deliberately never reloads /scan — a reload
  // mid-scan throws away a selfie, a position and possibly a queued tap. But a scan page sitting idle
  // at a poster IS safe to refresh, and leaving it on the old bundle is what breaks the next scan:
  // its lazily-loaded chunks no longer exist under the names it knows.
  const newBuildId = useAppUpdate()
  useEffect(() => {
    if (!newBuildId) return
    if (phase !== 'scanning' || result || busyRef.current) return
    // Nor while a scan this screen let go of with «Bağla» is still being sent: it is no longer this screen's, but a
    // reload would cut it off all the same (review, NIT 3).
    if (reloadsHeld()) return
    // Same key AutoUpdater uses, so the two can never reload for the same build twice.
    if (!mayReloadOnce('attendanceqr.reloadedFor', newBuildId)) return
    reloadPageNow()
  }, [newBuildId, phase, result])
  // The branch decides whether there is a poster to scan at all, so the pre-check must know the
  // profile BEFORE it opens the QR camera — and the profile arrives on its own request. A promise
  // rather than the state: runChecks starts the moment today's status is known, which can be before
  // that request returns, and losing that race would open a QR camera at a branch that has no QR.
  const profileReadyRef = useRef<Promise<MyProfile | null>>(Promise.resolve(null))
  const [noFacePhoto, setNoFacePhoto] = useState<string | null>(null)
  const [recheckMode, setRecheckMode] = useState<'ask' | 'final'>('ask')
  const recheckChoiceRef = useRef<((retake: boolean) => void) | null>(null)

  // Resolves the intro screen early when the employee taps "Hazıram"; the timeout resolves it anyway.
  const introSkipRef = useRef<(() => void) | null>(null)
  // Captures the selfie the instant the employee taps "Çək", instead of waiting the full hold.
  const captureNowRef = useRef<(() => void) | null>(null)
  // The two countdowns (intro, capture) keep their own time — see IntroCard and CaptureSeconds. They
  // used to be state on THIS component, updated on every animation frame, which re-rendered the whole
  // scan screen sixty times a second for six seconds to change one digit: on an old phone that is
  // the stutter people call «donur».

  // Track mount so an in-flight camera start can bail if the employee already left the screen.
  useEffect(() => {
    mountedRef.current = true
    let leave: () => void = () => {}
    leftRef.current = new Promise<typeof LEFT>((resolve) => { leave = () => resolve(LEFT) })
    readTimingSwitch(window.location.search)
    setTimingOn(timingEnabled())
    timingReset()
    // Send any scan failure that was captured while the phone was offline last time.
    void flushFailures()
    // Unlock the success chime on the first touch, so it can sound when the scan completes.
    primeFeedbackOnGesture()
    // Start fetching the QR library now, while the device/GPS checks run — so it's ready by the time
    // the camera opens instead of adding a wait there. Fire-and-forget; startCamera awaits it anyway, and says what
    // became of it. Caught here: a file that would not load was an unhandled rejection on every opening of this
    // screen — four of the five «Importing a module script failed» of one morning on iPhones (N3).
    void loadScanner().catch(() => {})
    // The device answer and the position, in parallel with today's status instead of after it. The
    // position only where the permission is already given: a phone that has never been asked gets
    // its question from the checklist, after the notification gate, as before.
    const device = askDevice()
    void device.then((got) => {
      timingMark('device')
      if (!got) timingNote('deviceLate', true)
    })
    // The checklist's position requests end with this screen; the scan's own do not (see refreshStopRef).
    const geoStop = new AbortController()
    geoStopRef.current = geoStop
    const refreshStop = new AbortController()
    refreshStopRef.current = refreshStop
    const head: NonNullable<typeof earlyRef.current> = {
      at: Date.now(), device, position: Promise.resolve(null), onLeft: null,
    }
    head.position = permissionState()
      .then((state) => (state === 'granted'
        ? getPosition((left) => head.onLeft?.(left), { accept: acceptOwnBranch(device), signal: geoStop.signal })
        : null))
      .catch(() => null)
    earlyRef.current = head
    void head.position.then((got) => { if (got) timingMark('position') })
    // Those checks are under way, so say so from the first moment — wherever the phone remembers that a
    // scan is still to be made today. An empty page while the server is being asked reads as a frozen app.
    if (scanExpected(decodeJwt(getToken() ?? '')?.sub ?? null)) {
      setChecks({ device: 'run', location: 'run', camera: 'idle' })
      setVerifying(true)
    }
    // Made here rather than once per component: the effect's cleanup disposes it, so a remount gets
    // its own (and a camera that was mid-start when the screen closed is released when it answers).
    const camera = new ScanCamera({
      readerId: READER_ID,
      load: loadQrScanner,
      classify: cameraFailKind,
      onState: onCameraState,
      log: logCamera,
    })
    cameraRef.current = camera
    // The camera too, where it is as good as certain a poster is about to be scanned — once this screen has been
    // painted. Started in the same moment as the mount, its first look at the reader (clientWidth) made the browser
    // lay out the whole new screen before it could show it: on a slow phone the tap on Home's button took 184 ms to
    // be answered instead of 112 (audit 03.12.2026, P1-8). The camera now starts a frame later, behind a screen that
    // is already up.
    earlyCameraWantedRef.current = true
    earlyCameraRef.current = afterPaint().then(() => openCameraEarly())
    return () => {
      mountedRef.current = false
      // Every wait of a scan under way ends now (orLeft); the scan itself goes on, and the home screen says so.
      leave()
      if (flowRef.current) noteLeftScanSending(decodeJwt(getToken() ?? '')?.sub ?? null, photoRef.current === 'wanted')
      earlyCameraWantedRef.current = false
      camera.dispose()
      if (cameraRef.current === camera) cameraRef.current = null
      // A front camera opened for a selfie that will now never be taken.
      const warm = selfieWarmRef.current
      selfieWarmRef.current = null
      void warm?.then(releaseStream)
      // The GPS watches this screen started (audit 03.12.2026, P2-16): they ran on for up to 55 s after it closed.
      // Not the scan's own request when a scan is under way — closing sends that scan (owner's decision, 04.12.2026),
      // and it needs its position.
      geoStop.abort()
      if (!flowRef.current) refreshStop.abort()
    }
  }, [])

  // Today's status decides whether the camera should even start — no point opening it if the
  // day is already complete (the backend would just reject with AlreadyCompleted anyway).
  useEffect(() => {
    void loadTodayStatus(true)
    // Photo settings: whether this employee is exempt, and whether their last check-in showed no
    // face. Best-effort — a failure here must not delay or block the scan, so nothing awaits it.
    profileReadyRef.current = getMyProfile()
      .then((r) => {
        const me = r.status === 200 && r.data && 'fullName' in r.data ? r.data : null
        if (me) {
          setProfile(me)
          // The branch facts, kept on the phone for the next open with no signal.
          const sub = decodeJwt(getToken() ?? '')?.sub ?? null
          rememberQrless(sub, me.qrlessCheckIn === true)
          rememberFence(sub, me.requireGeofence !== false)
          rememberFreeHours(sub, me.isFlexible === true)
          rememberShift(sub, me)
        }
        return me
      })
      // TOTAL — it can never reject. The pre-check awaits this before the camera, and a rejected
      // promise there threw out of runChecks and left every offline phone at every poster branch
      // with a black reader and no retry: the exact regression of the offline queue this app was
      // built to prevent. A failed profile means "not known", never "not scannable".
      .catch(() => null)
  }, [])

  // Decide the gate as soon as today's status is known: ask only before a check-IN, and only when the
  // day/age allowance permits. Everything else skips straight to the scanner.
  useEffect(() => {
    if (today.kind === 'loading' || pushGate !== 'undecided') return
    const show = today.kind === 'none' && shouldShowPushGate()
    if (show) {
      // Nothing films, and no checklist stands, behind the notification question.
      leaveCameraEarly()
      setVerifying(false)
    }
    setPushGate(show ? 'show' : 'skip')
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [today.kind, pushGate])

  // Run the pre-scan verification once today's status is known (and re-run on an explicit retry).
  // The day being already complete needs no camera at all.
  useEffect(() => {
    if (today.kind === 'loading') return
    if (today.kind === 'completed') {
      setVerifying(false)
      leaveCameraEarly()
      return
    }
    // A scan just finished and its result is on screen — don't re-verify (that would wipe it). The
    // employee restarts via "Yenidən skan et", which calls runChecks itself.
    if (scanDoneRef.current) return
    // Wait for the notification gate. runChecks ends by attaching html5-qrcode to the reader element,
    // which is hidden while the gate is up — attaching then fails and, since nothing re-ran when the
    // gate closed, the camera never opened at all. Depending on pushGate makes it start the moment
    // the gate goes away.
    if (pushGate !== 'skip') return
    void runChecks()
    return () => {
      void stopCamera()
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [today.kind, pushGate])

  // Failsafe: the checklist overlay must never stick. runChecks always clears `verifying` itself, but
  // if some await hangs unexpectedly, drop the overlay so the employee is never trapped — and never
  // drop it to nothing: with no position there is no camera beneath it, so the GPS help (and its
  // «Yenidən yoxla») takes its place. If the position comes after all, the checks carry on from there.
  useEffect(() => {
    if (!verifying) return
    const t = setTimeout(() => {
      leaveCameraEarly()
      setVerifying(false)
      setGeo((g) => (g.kind === 'checking' ? { kind: 'failed', fail: 'timeout' } : g))
    }, CHECKS_FAILSAFE_MS)
    return () => clearTimeout(t)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [verifying])

  // The three checks that really gate a scan — device binding, location, camera — run in order and
  // are shown one after another (ScanChecklist) so the process is visible, not a hidden pause.
  // Device is advisory (the server still enforces it on the scan); location is the real gate.
  /**
   * Open the QR camera now, while today's status, the device answer and the position are still on
   * their way — instead of after them. On an old phone a camera takes one to three seconds to open,
   * and that used to begin only when everything else had finished: «Kamera hazırlanır», alone on the
   * checklist, was the wait people saw.
   *
   * Only where it is as good as certain that a poster is about to be scanned, and where opening it
   * asks the person nothing:
   *  - the phone remembers that this person's branch HAS a poster;
   *  - it remembers today, today is not finished, and the notification question is not about to be
   *    shown (scanExpected — nothing films behind that question);
   *  - camera and location are both already allowed.
   * Anywhere else the camera waits for the checklist, as it always did. A poster read before the
   * checks have passed is not acted on (checksPassedRef), and every outcome that shows something
   * other than the camera lets it go again (leaveCameraEarly).
   *
   * Never in the Android app. There every camera request and (with «təxmini məkan») every location
   * request goes through ONE answer slot — BridgeWebChromeClient.permissionListener: two at once and
   * the first is never answered, while the second is answered twice, which crashes the app. So in the
   * app the two are always asked for one after the other; see also refreshPosition.
   */
  async function openCameraEarly(): Promise<CameraState | null> {
    if (isNativeApp()) return null
    const sub = decodeJwt(getToken() ?? '')?.sub ?? null
    if (recallQrless(sub) !== false || !scanExpected(sub)) return null
    const [camera, place] = await Promise.all([cameraAllowed(), permissionState()])
    if (!camera || place !== 'granted') return null
    if (!mountedRef.current || !earlyCameraWantedRef.current) return null
    // The checklist goes up now — its checks are in fact under way — with the reader beneath it.
    setCameraEarly(true)
    setVerifying(true)
    setChecks({ device: 'run', location: 'run', camera: 'run' })
    timingNote('earlyCamera', true)
    return startCamera()
  }

  /** The screen is about to show something that is not the camera: an early one is let go. */
  function leaveCameraEarly() {
    earlyCameraWantedRef.current = false
    earlyCameraRef.current = null
    setCameraEarly(false)
    void stopCamera()
  }

  async function runChecks() {
    const run = ++checksRunRef.current
    if (timingHas('checks')) timingReset()
    timingMark('checks')
    // The first checklist after the screen opens may find the camera already being opened
    // (openCameraEarly). Every other one starts from no camera: the reader is about to be hidden
    // (GPS is being re-checked), and a camera left wanted would be brought back behind whatever this
    // run ends up showing.
    const earlyCamera = earlyCameraRef.current
    earlyCameraRef.current = null
    if (!earlyCamera) leaveCameraEarly()
    checksPassedRef.current = false
    setVerifying(true)
    setCameraError(null)
    setResult(null)
    setRadiusFail(null)
    setAtBranch(null)
    setQrlessReady(null)
    setBranchUnknown(false)
    setMeasuredAway(null)
    setPhase('scanning')
    scanDoneRef.current = false
    busyRef.current = false
    setGeo({ kind: 'checking' })
    setChecks({ device: 'run', location: 'run', camera: earlyCamera ? 'run' : 'idle' })
    // Three rows, three things really happening at once: the camera's tick comes when it has a picture.
    void earlyCamera?.then((state) => {
      if (state?.status === 'live' && run === checksRunRef.current) setChecks((c) => ({ ...c, camera: 'ok' }))
    })

    // Device and GPS don't depend on each other — run them together so the employee waits for the
    // slower of the two, not the sum. Both are advisory-tolerant: a slow/failed device check passes.
    // The first checklist after the screen opens picks up the two requests that were made while
    // today's status was still loading (earlyRef); a retry, or a checklist that starts long after
    // the screen opened, asks again.
    const early = earlyRef.current
    earlyRef.current = null
    const head = early && Date.now() - early.at < EARLY_CHECKS_MAX_AGE_MS ? early : null
    // «Yenidən yoxla» can be tapped while this run is still waiting, and the screen can be closed. What
    // an overtaken run finds out is nobody's business any more: it must not put «GPS siqnal tapmadı»
    // over the newer run's camera, nor start a second one.
    const overtaken = () => run !== checksRunRef.current || !mountedRef.current
    let cameraLetGo = false
    const onLeft = (left: number) => {
      if (overtaken()) return
      setGeoWait(left <= 38 ? left : null)
      // This is going to be a long wait. A camera opened early would spend it decoding the inside of a
      // pocket ten times a second on a phone that has nothing to spare; it is opened again when there
      // is a position to scan with.
      if (left <= GEO_HELP_LEFT && earlyCamera && !cameraLetGo) {
        cameraLetGo = true
        leaveCameraEarly()
        setChecks((c) => ({ ...c, camera: 'idle' }))
      }
    }
    if (head) head.onLeft = onLeft
    const device = head ? head.device : askDevice()
    const place = (head ? head.position : Promise.resolve(null))
      .then((ready) => ready ?? getPosition(onLeft, { accept: acceptOwnBranch(device), signal: geoStopRef.current?.signal }))

    // 1) Device — advisory only; null (slow/failed) is treated as a pass. Both requests are already
    // running, so reading this one first costs nothing — and its row is ticked when ITS answer comes,
    // instead of spinning for as long as the satellites take.
    const dev = await device
    if (overtaken()) return
    timingMark('device')
    const deviceStep =
      dev && dev.status === 200 && dev.data && 'bound' in dev.data
        ? dev.data.revoked
          ? 'fail'
          : dev.data.bound
            ? 'ok'
            : 'warn' // not bound yet — it will be adopted on this scan (at the geofence)
        : 'ok'
    const assignedLocation =
      dev && dev.status === 200 && dev.data && 'location' in dev.data ? dev.data.location : null
    // Every branch the scan would accept. The server has always taken any branch of the same company
    // (the QR names one, and the geofence is checked against THAT), so the pre-check must judge
    // against all of them too — or it contradicts the server. Older servers send only `location`.
    const branches =
      dev && dev.status === 200 && dev.data && 'locations' in dev.data && dev.data.locations?.length
        ? dev.data.locations
        : assignedLocation ? [assignedLocation] : []
    fencesRef.current = { own: assignedLocation, all: branches }
    setChecks((c) => ({ ...c, device: deviceStep }))
    if (deviceStep === 'fail') {
      leaveCameraEarly()
      await delay(400)
      setVerifying(false)
      setResult({ tone: 'red', title: 'Cihaz ləğv edilib', detail: 'Administrator ilə əlaqə saxlayın.', final: true })
      setPhase('done')
      scanDoneRef.current = true
      return
    }

    // 2) Location — the real gate. A failure shows GpsHelp.
    const position = await place
    if (overtaken()) return
    timingMark('position')
    setGeoWait(null)
    if (!position.ok) {
      leaveCameraEarly()
      setChecks((c) => ({ ...c, location: 'fail' }))
      setGeo({ kind: 'failed', fail: position.kind })
      reportFailure(FAILURE_REASON[position.kind])
      await delay(900)
      if (!overtaken()) setVerifying(false)
      return
    }
    const accuracy = Math.round(position.coords.accuracy)
    timingNote('accuracy', accuracy)
    if (position.unrefined) timingNote('unrefined', true)
    setGeo({ kind: 'ready', accuracy })
    if (accuracy > POOR_ACCURACY_METERS) {
      // Coarse. Let the phone keep trying while the camera opens and the poster is aimed at —
      // otherwise the scan itself begins with the same wait again.
      const better = refreshPosition()
      if (position.unrefined) {
        // Taken at once because it was already inside: the phone was not given the time to do better,
        // so «GPS zəifdir» is neither reported nor left on screen until it has been.
        void better.then((got) => {
          if (!got.ok) return
          const refined = Math.round(got.coords.accuracy)
          if (refined > POOR_ACCURACY_METERS) reportFailure('GpsInaccurate', refined)
          if (mountedRef.current && refined < accuracy)
            setGeo((g) => (g.kind === 'ready' && run === checksRunRef.current ? { kind: 'ready', accuracy: refined } : g))
        })
      } else {
        reportFailure('GpsInaccurate', accuracy)
      }
    }

    // Geofence pre-check: is the phone inside ANY company branch? Caught here so they don't scan and
    // get rejected. The scan still checks against the QR's own location server-side, so this is
    // advisory — a "scan anyway" escape stays for the case the phone's position is simply wrong.
    //
    // It used to compare against the ASSIGNED branch only. A worker sent to help at another site
    // opened the app and read «İş yerində deyilsiniz» with a distance to a branch they were not at;
    // there was a "scan anyway" link under it, and nobody pressed it — the sentence had already told
    // them scanning was not allowed, so they went home unrecorded. Now the nearest branch decides,
    // and when they are inside one the screen names it instead.
    // The branch facts have to be in hand BEFORE the fence is judged, because whether the fence
    // refuses at all is one of them. Bounded (3 s) and total (the promise cannot reject); when it is
    // late the phone's own memory answers, and "never heard" means fenced — what every branch did
    // before the switch existed.
    const myId = decodeJwt(getToken() ?? '')?.sub ?? null
    const me = await Promise.race([profileReadyRef.current, delay(3000).then(() => null)])
    if (overtaken()) return
    const known = me ? me.qrlessCheckIn === true : recallQrless(myId)
    const fenced = me ? me.requireGeofence !== false : recallFence(myId)
    if (known === null) setBranchUnknown(true)

    // The fence the phone is in, for the routing below — null when there is no branch list at all.
    let hit: { id: string | null; name: string } | null = null
    if (branches.length > 0) {
      const ranked = branches
        .map((b) => ({
          ...b,
          dist: Math.round(distanceMeters(position.coords.latitude, position.coords.longitude, b.latitude, b.longitude)),
        }))
        .sort((a, b) => a.dist - b.dist)
      const inside = ranked.find((b) => b.dist <= b.radiusMeters)
      hit = inside ? { id: inside.id ?? null, name: inside.name } : null
      if (!inside) {
        const nearest = ranked[0]
        // Their own branch only MEASURES? Then the pre-check must not refuse what the server will
        // record — otherwise switching the wall off in the admin panel changes nothing anybody can
        // see, which is exactly what happened the first time it was switched on: the test worker met
        // «Yeriniz təsdiqlənmədi» and the scan never reached the server at all.
        if (mayPassOutsideFence(fenced)) {
          setMeasuredAway({ distance: nearest.dist, name: nearest.name })
        } else {
          leaveCameraEarly()
          setChecks((c) => ({ ...c, location: 'fail' }))
          await delay(900)
          if (overtaken()) return
          setVerifying(false)
          setRadiusFail({ distance: nearest.dist, name: nearest.name })
          return
        }
      } else {
        setAtBranch(inside.name)
      }
    }
    setChecks((c) => ({ ...c, location: 'ok', camera: c.camera === 'ok' ? 'ok' : 'run' }))

    // No poster at this branch: there is nothing to point the camera at. The branch itself says so
    // (profile.qrlessCheckIn), the fence has just passed, and from here the flow is the SAME one a
    // decoded QR would enter — selfie, retake check, submit — with no token for the server to read.
    //
    // Three things this wait is NOT: unbounded (3 s, like the device check — a wedged profile request
    // must not hold the camera shut for 640 people at 08:00), fatal (the promise cannot reject), or the
    // only source (the phone remembers the fact from the last profile it saw, so a QR-less worker with
    // no signal still gets the selfie path). And the route is decided by PLACE, the way the server
    // decides it — see qrlessRoute — so a driver helping at a branch that HAS a poster gets the camera.
    if (qrlessRoute({ known, ownLocationId: me?.locationId, insideId: hit?.id }) === 'selfie') {
      leaveCameraEarly()
      setChecks((c) => ({ ...c, camera: 'ok' }))
      setVerifying(false)
      setQrlessReady({ me, branch: hit?.name ?? null })
      return
    }

    // 3) Camera. The reader becomes visible with this render (phase 'scanning' + geo ready); the
    // camera waits for it to be on screen before attaching — see lib/scanCamera. Opened early, it is
    // usually up by now, and this only collects what became of it.
    checksPassedRef.current = true
    const opened = earlyCamera ? await earlyCamera : null
    if (overtaken()) return
    // What it is NOW, not what it was when it opened: it may have been let go during a long wait (above),
    // or taken away by the phone and brought back since. Not running at all — then it is started here.
    const held = opened ? cameraRef.current?.current : undefined
    // It may have failed before this checklist cleared the screen for itself: say so again.
    if (held?.status === 'failed') setCameraError(held.kind)
    const camera = held && held.status !== 'idle' ? held : await startCamera()
    setCameraEarly(false)
    // Overtaken — a newer run, a stop, or the app went to the background. Whoever overtook it owns
    // the checklist now; when nobody does (the background), it must not be left up.
    if (camera.status === 'idle') {
      if (run === checksRunRef.current) setVerifying(false)
      return
    }
    if (camera.status === 'live') {
      // The picture is up: nothing left to wait for, so the checklist goes at once.
      setChecks((c) => ({ ...c, camera: 'ok' }))
      setVerifying(false)
    } else if (camera.status === 'slow' || camera.status === 'starting') {
      // Asked, not answered yet — or being brought back: step aside so the reader and its note («Kamera
      // açılır…», «hələ açılmayıb») can be seen.
      setVerifying(false)
    } else {
      // onCameraState set cameraError — reveal CameraHelp.
      setChecks((c) => ({ ...c, camera: 'fail' }))
      await delay(700)
      setVerifying(false)
    }
  }

  // Escape hatch from the geofence pre-check: the QR's own location is the final word (the employee
  // may legitimately be at a different location), so let them open the camera and let the server decide.
  function scanAnyway() {
    checksPassedRef.current = true
    setRadiusFail(null)
    setChecks((c) => ({ ...c, location: 'ok', camera: 'ok' }))
    // The server is the final word on the fence either way; at a QR-less branch it is reached
    // without a poster, so the escape hatch offers the same «Giriş et» button — still a tap.
    const escapeId = decodeJwt(getToken() ?? '')?.sub ?? null
    const known = profile ? profile.qrlessCheckIn === true : recallQrless(escapeId)
    // `outside: true` — this path is only ever reached from the "you are N m away" card, and the card
    // below must not then greet them with «Filialınızın ərazisindəsiniz». Telling somebody they are at
    // work immediately after telling them they are not is the exact contradiction this screen was
    // rewritten to stop making.
    if (qrlessRoute({ known, ownLocationId: profile?.locationId, insideId: null }) === 'selfie')
      setQrlessReady({ me: profile, branch: null, outside: true })
    else void startCamera()
  }

  /**
   * The day, corrected by what is still sitting on this phone.
   *
   * Every fallback in loadTodayStatus lands on 'none' — a timeout, a non-200, a thrown fetch — which
   * is right when the server genuinely has nothing, and wrong in the one case that matters: the
   * employee checked in with no signal, so the check-in is in IndexedDB and the server has never
   * heard of it. The screen then treated their CHECK-OUT as a check-in and asked for a selfie, which
   * is what got reported.
   *
   * The queue is read by the server's own rules (lib/att, withPendingScans): an arrival on the phone
   * is 'in-progress', and 'completed' only for a check-out the server will in fact take — never a
   * double tap, an early tap without its «bəli», or a long flexible session nobody answered about.
   * Guessing "at work" costs at most a selfie nobody needed; guessing "finished" costs a day's pay.
   */
  /**
   * `answer`: the server's word about today — a row (maybe last night's, carried over), or null for «nothing today» —
   * when it gave one, now or earlier today; undefined when there is none to be had.
   */
  function withQueued(info: TodayInfo, queued: QueuedScan[], answer?: AttendanceRecord | null): TodayInfo {
    if (info.kind === 'loading') return info
    if (info.kind === 'completed') {
      // «Finished» by an answer heard earlier — or by the phone's own close of this evening's exit — while a night worker's
      // day takes tonight's arrival from now on (lib/att, nightMayOpenNow: the server's rule). Read as finished, the camera
      // stayed shut and tonight was not scanned at all with no signal (round 2, the independent review's re-check). Read
      // on as the server's own «may scan again» is: tonight's arrival may already wait in the queue, and then this scan
      // is its exit, not another arrival.
      if (!nightMayOpenNow(dayFacts(answer))) return info
      info = { kind: 'none', again: true }
    }
    // The home card's reading of the queue and of last night — the same facts, read by the same rules (dayRules) — so
    // the two screens can never tell one person two things (SF-2). The scan screen used to read the queue against
    // today alone: a 02:00 exit kept on the phone became «Giriş: 02:00 (📴 telefonda) — hələ çıxış etməmisiniz», and on
    // «Elastik» the second tap that invites opens a new session on the server.
    const rules = dayRules(dayFacts(answer), queued)
    // Last night's stretch is not today's: as on Home, it is read as last night (nightAt) — which also asks again
    // whether it still closes now, for an answer the phone kept from this morning.
    const state: TodayState = info.kind === 'in-progress' && !info.night
      ? { kind: 'in', checkIn: info.checkInAtUtc }
      // Unknown stays unknown but for last night's way out: anything else a queued tap could be either.
      : { kind: 'none', ...(info.kind === 'none' && info.unknown ? { unknown: info.unknown } : {}), ...(info.kind === 'none' && info.again ? { again: 'second' as const } : {}) }
    const day = withPendingScans(state, queued, todayStr(), rules)
    if (day.kind === 'done') {
      // Finished on the phone — but open for the next scan where the server would take one: «Elastik» any time, and
      // after last night's exit once it is past noon (openAfterQueuedExit). «Completed» shuts the checklist and the
      // camera, and a night worker who tapped out at 02:00 with no signal could not arrive at 21:00 (review, BLOCKER).
      // And a night worker's morning finished on the phone, from tonight's early tolerance on (nightMayOpenAfterExit —
      // round 2, the review's last look: offline all day, the 17:51 exit queued, tonight could not be scanned at 18:10).
      if (openAfterQueuedExit(day, rules.flexible === true) || nightMayOpenAfterExit(dayFacts(answer), day))
        return {
          kind: 'none',
          lastOut: day.checkOut,
          ...(day.night ? {} : { again: true }),
          ...(info.kind === 'none' && info.unknown ? { unknown: info.unknown } : {}),
        }
      return { kind: 'completed', checkInAtUtc: day.checkIn, checkOutAtUtc: day.checkOut, pending: true }
    }
    if (day.kind === 'in' && day.pending)
      return { kind: 'in-progress', checkInAtUtc: day.checkIn, pending: true }
    if (day.kind === 'in') return info
    // Nothing of today's, and last night's stretch still open now: this scan is its check-out, as Home's night card
    // says — not an arrival with a selfie (N2).
    const night = day.kind === 'none' && !day.again ? rules.nightNow() : null
    // (Its arrival may itself still be on this phone — SF-3: then it says so.)
    if (night) return { kind: 'in-progress', checkInAtUtc: night.checkIn, night: true, ...(night.pending ? { pending: true } : {}) }
    // A night that no longer closes (kept since this morning, and it is past noon now): today has nothing yet.
    return info.kind === 'in-progress' ? { kind: 'none' } : info
  }

  /**
   * What the phone knows of this person's days: what it kept (lib/todayCache — Home's last word, and this screen's), with
   * the profile this screen has just loaded and the server's answer about today in front of it.
   */
  function dayFacts(answer?: AttendanceRecord | null): DayFacts | null {
    const kept = knownDayFacts(decodeJwt(getToken() ?? '')?.sub ?? null)
    const me = profileRef.current
    if (!kept && !me && !answer) return null
    const rows = kept?.records ?? []
    return {
      shiftStart: me ? me.shiftStart : kept?.shiftStart,
      shiftEnd: me ? me.shiftEnd : kept?.shiftEnd,
      isFlexible: me ? me.isFlexible : kept?.isFlexible,
      records: answer ? [...rows.filter((r) => !(r.attendanceDate === answer.attendanceDate && r.checkInAtUtc === answer.checkInAtUtc)), answer] : rows,
      // The server's answer about today, when there is one, is the word on «now»; the rows here are the phone's memory.
      answered: answer !== undefined,
      kept: true,
    }
  }

  /** `opening`: the screen has just been opened — the one call that may take Home's answer (below). */
  async function loadTodayStatus(opening = false) {
    // Scoped to the signed-in account, exactly as the drain is: on a shared brigade phone the queue
    // holds other people's taps, and reading them as this employee's would be the same
    // misattribution the queue's own employeeId stamp exists to prevent.
    const me = decodeJwt(getToken() ?? '')?.sub ?? null
    const queued = await scansFor(me).catch(() => [] as QueuedScan[])
    // The server's answer about today, or that there was none to be had. The answer goes on to withQueued as well: it may
    // be last night's row, carried over (N2), and the rules read last night from it.
    const settle = (heard: AttendanceRecord | null | { unknown: 'offline' | 'server' }, asOf: number | null = null) => {
      // undefined: no answer to be had (SHOULD-FIX A tells it from null, the server's «nothing today»).
      const answer = heard && 'unknown' in heard ? undefined : heard
      const info: TodayInfo = heard && 'unknown' in heard ? { kind: 'none', unknown: heard.unknown } : recordToTodayInfo(answer ?? undefined)
      // The day as it was when the screen opened: the one read again after the scan already contains it.
      if (!timingHas('today')) timingNote('day', info.kind === 'none' && info.again ? 'again' : info.kind)
      timingMark('today')
      setTodayAsOf(asOf)
      setToday(withQueued(info, queued, answer))
    }
    // Home asks the server about today and, with no check-in yet, comes straight here. That answer is
    // a moment old; asking the same question again was a whole round trip before the checks could
    // even begin — on a weak signal, seconds of an empty screen. Taken only on opening, only while
    // seconds old, and never with a scan still waiting on this phone (the drain may be sending it
    // right now, which changes the day). The server still judges the scan itself, as always.
    if (opening && queued.length === 0) {
      const known = knownToday(me)
      const age = known ? Date.now() - known.atMs : -1
      if (known && age >= 0 && age < FRESH_TODAY_MS) {
        settle(known.record)
        return
      }
    }
    // No answer from the server. What it said last, labelled as such — or an honest «unknown». Never
    // «none»: that told people checked in since 07:38 they had not checked in, and the scan they then
    // made became their check-out.
    const fallback = () => {
      timingNote('todayFallback', true)
      const known = knownToday(me)
      if (known) settle(known.record, known.atMs)
      else settle({ unknown: whyUnreachable() })
    }
    try {
      // Bounded: a request that never settles used to leave `today` on 'loading' forever, and the
      // whole scan flow waits on that — the screen simply never moved. Falling back to 'none' lets the
      // checks (and the camera) start; the server is the authority on check-in vs check-out anyway.
      // Only today's row — a single indexed lookup, so history size no longer delays camera-start.
      //
      // On opening, with today's answer already on the phone (same company date), a weak line holds the screen for
      // TODAY_PATIENCE_MS at most, not eight seconds (audit 03.12.2026, P2-5): it goes on with what the phone knows,
      // labelled with when it knew it, and the server's answer takes its place when it comes — unless a scan has
      // begun by then, which the server judges anyway.
      const request = getMyToday()
      const known = opening ? knownToday(me) : null
      const res = await Promise.race([
        request,
        delay(known ? TODAY_PATIENCE_MS : 8000).then(() => null),
      ])
      if (!res) {
        fallback()
        if (known) {
          void Promise.race([request, delay(8000 - TODAY_PATIENCE_MS).then(() => null)])
            .then((late) => {
              if (!late || !todayAnswered(late.status)) return
              heardToday(me, late.data ?? null)
              if (!mountedRef.current || flowRef.current || scanDoneRef.current) return
              setTodayAsOf(null)
              setToday(withQueued(recordToTodayInfo(late.data ?? undefined), queued, late.data ?? null))
            })
            .catch(() => { /* the phone's answer stands */ })
        }
        return
      }
      const { status, data } = res
      // 204 is an answer too — «no scan yet today» (see todayAnswered).
      if (!todayAnswered(status)) {
        fallback()
        return
      }
      heardToday(me, data ?? null)
      settle(data ?? null)
    } catch {
      fallback()
    }
  }

  /** The server's answer about today, kept on the phone: as today's word, and as a row last night is judged by (SF-2). */
  function heardToday(me: string | null, record: AttendanceRecord | null) {
    rememberToday(me, record)
    if (record) rememberRecords(me, [record], 'merge')
  }

  /**
   * Ask for the QR camera. Resolves with the first thing worth telling — live, failed, or «slow»
   * (asked, not answered) — or idle when something newer took over. Everything after that arrives
   * through onCameraState, including the restarts nobody on this page asked for.
   *
   * `askedByHand`: the employee tapped «Yenidən cəhd et» under a camera that has not answered.
   */
  function startCamera(askedByHand = false): Promise<CameraState> {
    scanDoneRef.current = false
    setCameraError(null)
    setCameraSlow(false)
    setResult(null)
    setPhase('scanning')
    busyRef.current = false
    const camera = cameraRef.current
    if (!camera) return Promise.resolve({ status: 'idle' })
    // `fresh` only for a tap on «Yenidən cəhd et»: everything else waits for the request that is
    // already with the browser instead of making a second one behind it.
    return camera.start(onDecoded, { fresh: askedByHand })
  }

  /**
   * What became of the camera. Called for every change — the ones this page asked for and the ones it
   * did not: back from the background, a stream the phone took away, a late answer from the browser.
   */
  function onCameraState(state: CameraState) {
    if (!mountedRef.current) return
    switch (state.status) {
      case 'starting':
        // A fresh camera session starts with a clean slate — a hint earned aiming at last
        // attempt's wrong code must not greet this one. And the reader must be on screen for the
        // camera to attach to it, so a previous failure's help steps aside.
        foreignRef.current.reset()
        setForeignQr(false)
        setCameraError(null)
        setCameraSlow(false)
        setCameraOpening(true)
        // A restart is a new track, and a new track's flash is off — whatever the button last said.
        setTorchAvailable(false)
        setTorchOn(false)
        break
      case 'slow':
        setCameraOpening(false)
        setCameraSlow(true)
        break
      case 'live':
        timingMark('camera')
        setCameraOpening(false)
        setCameraSlow(false)
        setCameraError(null)
        detectTorch() // the track is live now — see whether it can light the flash
        break
      case 'failed':
        setCameraOpening(false)
        setCameraSlow(false)
        setTorchAvailable(false)
        setTorchOn(false)
        // The scanner file itself would not load — almost always a bundle left over from before a
        // deploy. Reload into the new one instead of blaming the camera.
        if (state.kind === 'loadfailed' && reloadForStaleBundle()) return
        setCameraError(state.kind)
        // Surface it to the admin's Problems screen — a phone whose camera won't open is a scan that
        // silently never happened, otherwise visible only as a phone call. The KIND goes with it:
        // these all used to arrive as one 'CameraBlocked', so the screen could say a scan failed but
        // never why, and "have you allowed the camera?" was the only answer anyone could give.
        reportFailure(CAMERA_FAIL_REASON[state.kind])
        break
      case 'idle':
        // The torch dies with the track; forget it so a fresh start re-detects on the new stream.
        setCameraOpening(false)
        setCameraSlow(false)
        setTorchAvailable(false)
        setTorchOn(false)
        break
    }
  }

  // Whether the running back-camera track can toggle its torch. Best-effort: getRunningTrackCapabilities
  // throws if the scanner isn't running, and many devices/browsers simply don't report `torch`.
  function detectTorch() {
    try {
      const caps = cameraRef.current?.liveScanner?.getRunningTrackCapabilities() as (MediaTrackCapabilities & { torch?: boolean }) | undefined
      setTorchAvailable(caps?.torch === true)
    } catch {
      setTorchAvailable(false)
    }
  }

  // Toggle the flash on the live scan track. Never touches the scan pipeline — a failure just hides
  // the button (the torch isn't usable) and scanning continues exactly as before.
  async function toggleTorch() {
    const scanner = cameraRef.current?.liveScanner
    if (!scanner) return
    const next = !torchOn
    try {
      await scanner.applyVideoConstraints({ advanced: [{ torch: next }] } as unknown as MediaTrackConstraints)
      setTorchOn(next)
    } catch {
      setTorchAvailable(false)
      setTorchOn(false)
    }
  }

  // Release the QR camera. Resolves once nothing of this page holds it — the selfie's front camera
  // is opened right after, and iOS Safari allows only one camera at a time.
  async function stopCamera() {
    // The torch dies with the track; forget it so a fresh start re-detects on the new stream.
    setTorchAvailable(false)
    setTorchOn(false)
    await cameraRef.current?.stop()
  }

  // --- the position a scan is sent with -------------------------------------

  /**
   * Start taking a NEW position now, in the background. Called when the poster is read (so it is
   * taken while the selfie is) and after a coarse first fix (so the phone keeps refining while the
   * poster is aimed at). No scan waits on it; it answers with what it found, for whoever asks.
   *
   * Not in the Android app: this runs while a camera is being opened, and there the two may not be
   * asked for together (see openCameraEarly). A phone on «təxmini məkan» is exactly the one that gets
   * a coarse fix AND sends every location request through the shared answer slot. The app asks for the
   * position after the selfie, as it always did.
   */
  function refreshPosition(): Promise<GeoResult> {
    if (isNativeApp()) return Promise.resolve({ ok: false, kind: 'unavailable' })
    const current = refreshRef.current
    // Already under way, or only just in: one is enough.
    if (current && !current.value) return current.result
    if (current?.value?.ok && Date.now() - current.value.receivedAt <= REFRESH_REUSE_MS) return current.result
    const entry: { result: Promise<GeoResult>; value: GeoResult | null } = {
      result: getPosition(undefined, { fresh: true, signal: refreshStopRef.current?.signal }),
      value: null,
    }
    void entry.result.then((got) => { entry.value = got })
    refreshRef.current = entry
    return entry.result
  }

  /**
   * Where the phone is, for the scan that is about to be sent.
   *
   * It used to be asked for only now — after the selfie — so «Yoxlanılır…» opened with a wait for
   * the satellites: nothing on a phone with a recent fix, a second or two on most, and the full
   * fifteen seconds of refinement, every single scan, on a phone that only ever gets a coarse one.
   * The background request has usually answered by now. When it has, and its fix is no older than an
   * ordinary request would accept, that is the position; when it has not, it is raced with the
   * ordinary request — so this is never slower than asking once, and never sends an older position
   * than before.
   *
   * `fence`: the one the server will judge this scan by — the poster's branch, or with no poster the
   * person's own. The ordinary request stops at a coarse fix that is already inside it. Null when the
   * phone does not know the branch: then it waits as it always did.
   */
  function positionForScan(fence: Fence | null): Promise<GeoResult> {
    const ask = () => getPosition(undefined, {
      accept: Promise.resolve(fence ? (coords: GeolocationCoordinates) => insideFence(coords, fence) : null),
    })
    const refresh = refreshRef.current
    refreshRef.current = null
    if (!refresh) return ask()
    const got = refresh.value
    if (got?.ok && Date.now() - got.receivedAt <= POSITION_MAX_AGE_MS) return Promise.resolve(got)
    return firstPosition(got ? [ask()] : [refresh.result, ask()])
  }

  /** The fence a scan with this token is judged by, when the phone knows it. */
  function fenceFor(qrToken: string): Fence | null {
    const { own, all } = fencesRef.current
    if (qrToken === '') return own
    const id = qrLocationId(qrToken)
    return all.find((b) => b.id != null && b.id.toLowerCase() === id) ?? null
  }

  /**
   * `work`, or LEFT the moment the screen is closed — whichever comes first. Whatever `work` brings after that is
   * the caller's to let go of: a camera that opens late is released when it arrives.
   */
  function orLeft<T>(work: Promise<T>): Promise<T | typeof LEFT> {
    if (!mountedRef.current) return Promise.resolve(LEFT)
    return leftRef.current ? Promise.race([work, leftRef.current]) : work
  }

  /**
   * The card of the scan under way: on this screen — or, if it was closed meanwhile, on the home screen, so the
   * person learns what became of a scan they did not wait for instead of scanning again (lib/leftScan).
   */
  function show(card: Card) {
    if (mountedRef.current) {
      setResult(card)
      return
    }
    handOverLeftScan(decodeJwt(getToken() ?? '')?.sub ?? null, card, photoRef.current === 'wanted')
  }

  // --- selfie (photo audit) front camera ------------------------------------

  // Holds on the intro card until the employee taps "Hazıram" or INTRO_MS elapses, whichever comes
  // first. Never rejects: the scan must continue either way.
  function waitForIntro(): Promise<void> {
    return new Promise((resolve) => {
      let settled = false
      const finish = () => {
        if (settled) return
        settled = true
        clearTimeout(timer)
        introSkipRef.current = null
        resolve()
      }
      const timer = setTimeout(finish, INTRO_MS)
      introSkipRef.current = finish
    })
  }

  // Opens the front camera ON DEMAND (the caller must have released the QR/back camera first — iOS
  // Safari allows only one camera at a time) and shows the employee what it sees for a moment before
  // taking the frame. The capture is DISCLOSED, not covert: the phone lights its camera indicator
  // anyway, and someone who knows they are being photographed both holds the phone properly (one
  // face, straight on) and is actually deterred from scanning for a colleague. Returns a data URL,
  // or null if anything is unavailable — the check-in never depends on it.
  //
  // `warm`: a front camera that was opened ahead of time, while the intro was on screen (see
  // openSelfieCamera). It only ever saves the wait — if it failed, was taken back by the phone, or
  // shows no picture, the camera is asked for here exactly as it always was.
  //
  // Only ever while the screen is open. Every wait below gives way the moment it is closed (orLeft), and then no
  // camera is opened and no frame is taken: the check-in goes on without a photo (owner's decision, 04.12.2026).
  // The fallback camera used to be opened with no such check, so leaving while the front camera was still starting
  // sent a selfie of whatever was in front of the phone after the person had gone (audit 03.12.2026, P0-1).
  async function captureSelfie(warm: Promise<MediaStream | null> | null = null): Promise<string | null> {
    const video = selfieVideoRef.current
    let stream: MediaStream | null = null
    noPhotoRef.current = 'left'
    /** No photo, and why — the scan's telemetry says how often old phones lose their selfie, and to what. */
    const without = (why: NoPhotoReason): null => {
      noPhotoRef.current = mountedRef.current ? why : 'left'
      return null
    }
    /**
     * The front camera — never for a closed screen, never for longer than FRONT_CAMERA_TIMEOUT_MS, and let go if it
     * arrives after either: nobody is waiting for it then.
     */
    const openFront = async (): Promise<MediaStream | null> => {
      if (!mountedRef.current) return null
      let gaveUp = false
      const opening = openFrontCamera(() => mountedRef.current && !gaveUp)
      const got = await orLeft(Promise.race([opening, timeoutFor(FRONT_CAMERA_TIMEOUT_MS)]))
      if (got !== LEFT && got !== TIMED_OUT) return got
      gaveUp = true
      void opening.then(releaseStream, () => {})
      if (got === TIMED_OUT) throw Object.assign(new Error('the front camera did not answer'), { name: 'CameraTimeout' })
      return null
    }
    try {
      // From here this function owns the early camera: every way out below releases it. Closed while it is still
      // opening, it is let go when it arrives (openSelfieCamera, and the cleanup that owns selfieWarmRef). A camera
      // that has not answered within FRONT_CAMERA_TIMEOUT_MS is not asked again: a phone that hangs on the first ask
      // hangs on the second.
      const early = warm ? await orLeft(Promise.race([warm, timeoutFor(FRONT_CAMERA_TIMEOUT_MS)])) : null
      if (early === LEFT) return without('left')
      if (warm && selfieWarmRef.current === warm) selfieWarmRef.current = null
      if (early === TIMED_OUT) {
        void warm?.then(releaseStream, () => {})
        return without('timeout')
      }
      stream = early
      if (!video || !navigator.mediaDevices?.getUserMedia) return without('unsupported')

      // The phone may have taken it back meanwhile (the app went to the background on the intro).
      if (stream && !stream.getVideoTracks().some((t) => t.readyState === 'live')) {
        releaseStream(stream)
        stream = null
      }
      const wasEarly = stream !== null
      // Opened early, it is ready before the preview has even been drawn: let the screen show it.
      // Bounded — a page in the background gets no animation frames at all.
      if (wasEarly) await Promise.race([new Promise((r) => requestAnimationFrame(() => r(null))), delay(120)])
      if (!stream) stream = await openFront()
      if (!stream) return without('left')
      video.srcObject = stream
      await orLeft(playPreview(video))
      // Wait for a real frame (+ a short settle for exposure/focus) so it isn't black, with a timeout.
      if ((await orLeft(waitForVideoFrame(video, 2500))) === LEFT) return without('left')
      if (video.videoWidth === 0 && wasEarly) {
        // The early camera gave no picture. Ask once more, the ordinary way, before giving up on it.
        releaseStream(stream)
        stream = null
        video.srcObject = null
        stream = await openFront()
        if (!stream) return without('left')
        video.srcObject = stream
        await orLeft(playPreview(video))
        if ((await orLeft(waitForVideoFrame(video, 2500))) === LEFT) return without('left')
      }
      if (video.videoWidth === 0) return without('noframe')

      setPhotoLive(true)
      timingMark('preview')
      // Auto-capture after the hold, OR the moment the employee taps "Çək" — so a ready person doesn't
      // wait out the full window, while a hesitant one is still captured automatically.
      const held = await orLeft(new Promise<void>((resolve) => {
        let done = false
        const finish = () => {
          if (done) return
          done = true
          clearTimeout(timer)
          captureNowRef.current = null
          resolve()
        }
        const timer = setTimeout(finish, PHOTO_HOLD_MS)
        captureNowRef.current = finish
      }))
      // Closed while the preview was up: nothing is taken. The only frame ever kept is one the person was looking at.
      if (held === LEFT || !mountedRef.current) return without('left')
      const photo = await frameToJpeg(video)
      timingMark('photo')
      if (!photo) return without('noframe')
      noPhotoRef.current = null
      return photo
    } catch (err) {
      // No front camera / permission denied / still busy after every retry — skip the photo, check-in proceeds
      // without it.
      return without(noPhotoReasonOf(err))
    } finally {
      releaseStream(stream)
      if (video) video.srcObject = null
      setPhotoLive(false)
    }
  }

  /**
   * Open the front camera now, without waiting — called the moment the QR camera has been released,
   * before the intro card. On an old phone a camera takes one to three seconds to open; that used
   * to be spent on «Kamera hazırlanır…» AFTER «Hazıram», and is now spent while the card that says
   * «İndi şəkil çəkiləcək» is being read. Nothing is captured until the preview and its countdown
   * are on screen, as before. Never rejects: a camera that will not open early is asked for again
   * at the usual moment (captureSelfie).
   */
  function openSelfieCamera(): Promise<MediaStream | null> {
    if (!navigator.mediaDevices?.getUserMedia) return Promise.resolve(null)
    const warm = delay(SELFIE_WARM_DELAY_MS)
      // Closed already: do not open a camera for a screen that is gone.
      .then(() => (mountedRef.current ? navigator.mediaDevices.getUserMedia(FRONT_CAMERA) : null))
      .then(
        (stream) => {
          // The screen was closed while the phone was still opening it: nobody is left to release it.
          if (stream && !mountedRef.current) {
            releaseStream(stream)
            return null
          }
          return stream
        },
        () => null,
      )
    selfieWarmRef.current = warm
    return warm
  }

  /** Shows the retake prompt and resolves with what they chose. Never rejects — either answer
   *  continues the check-in. In 'final' mode there is nothing left to choose: it states what will be
   *  recorded and waits for an acknowledgement.
   *  Closed instead of answered: no retake — the check-in goes on with the photo already taken, one the person saw
   *  being taken and was shown. It used to wait for an answer that could never come, and the check-in was never sent. */
  function askForRetake(photo: string, mode: 'ask' | 'final'): Promise<boolean> {
    if (!mountedRef.current) return Promise.resolve(false)
    return new Promise((resolve) => {
      setNoFacePhoto(photo)
      setRecheckMode(mode)
      setPhase('recheck')
      recheckChoiceRef.current = (retake) => {
        recheckChoiceRef.current = null
        setNoFacePhoto(null)
        resolve(retake)
      }
      void leftRef.current?.then(() => recheckChoiceRef.current?.(false))
    })
  }

  /** Asks «Siz artıq işdəsiniz — işdən çıxırsınız?» and resolves with the answer. Never rejects.
   *  Closed instead of answered is a «no»: nobody said they are leaving, so no check-out is recorded. */
  function askEarlyCheckOut(checkInIso: string | null, flexible = false): Promise<boolean> {
    if (!mountedRef.current) return Promise.resolve(false)
    return new Promise((resolve) => {
      setEarlyOutCheckIn(checkInIso ?? '')
      // The server says so when it asks; offline, the profile does. Read through the ref, not the state — the
      // scan may have started before the profile arrived, and the state seen here would be that render's.
      setEarlyOutFlexible(flexible)
      if (!flexible) {
        // Offline the profile request fails too: what the last profile said is kept on the phone.
        if (recallFreeHours(decodeJwt(getToken() ?? '')?.sub ?? null) === true) setEarlyOutFlexible(true)
        void profileReadyRef.current.then((p) => { if (p?.isFlexible) setEarlyOutFlexible(true) })
      }
      setPhase('confirmOut')
      earlyOutChoiceRef.current = (leaving) => {
        earlyOutChoiceRef.current = null
        setEarlyOutCheckIn(null)
        resolve(leaving)
      }
      void leftRef.current?.then(() => earlyOutChoiceRef.current?.(false))
    })
  }

  /**
   * The selfie for a scan that turned out to be an arrival after it began as a check-out: «Elastik qrafik», answered
   * «new» to the long-session question. The same capture a check-in has — skipped for somebody exempt, and never for a
   * closed screen — and, like it, never a reason for the scan not to go: null when there is none.
   */
  async function arrivalSelfie(): Promise<string | null> {
    if (profileRef.current?.photoRequired === false || !mountedRef.current) return null
    photoRef.current = 'wanted'
    setPhase('photo')
    const photo = await captureSelfie(openSelfieCamera())
    photoRef.current = photo ? 'taken' : mountedRef.current ? 'failed' : 'wanted'
    if (!photo) timingNote('noPhoto', noPhotoRef.current ?? 'error')
    return photo
  }

  /**
   * «Çıxış selfisi»: is this scan a check-out the company wants photographed? Only for a day the phone knows is open,
   * never for somebody exempt from photos, and not inside the double-tap window — the server takes no check-out there,
   * and a selfie for a scan that records nothing would be a photo taken for nothing. The switch is the company's as this
   * phone last heard it; the server decides again, and drops a photo it did not ask for unread.
   */
  function exitSelfieWanted(me: MyProfile | null): boolean {
    const known = todayRef.current
    if (known.kind !== 'in-progress' || me?.photoRequired === false) return false
    if (!companyFeatureOn(COMPANY_FEATURE.ExitFaceCheck)) return false
    return Date.now() - Date.parse(known.checkInAtUtc) >= DOUBLE_TAP_MS
  }

  /** «Elastik qrafik» — by the profile this screen loaded, else by what the phone kept of the last one. */
  function flexibleNow(): boolean {
    const me = profileRef.current
    return me ? me.isFlexible === true : recallFreeHours(decodeJwt(getToken() ?? '')?.sub ?? null) === true
  }

  /**
   * «Elastik qrafik»: «finishing the session you started at 18:00?» — resolves with the answer. Asked only when the
   * session has run long (FlexibleScanRules.ConfirmAfterHours); the server decides that, never the phone.
   * Null when the screen was closed instead: only the person can say which it was, so nothing is sent.
   */
  function askLongSession(checkIn: string, hours: number, sameDay: boolean): Promise<'close' | 'new' | null> {
    if (!mountedRef.current) return Promise.resolve(null)
    return new Promise((resolve) => {
      setLongAsk({ checkIn, hours, sameDay })
      setPhase('confirmLong')
      longChoiceRef.current = (answer) => {
        longChoiceRef.current = null
        setLongAsk(null)
        resolve(answer)
      }
      void leftRef.current?.then(() => longChoiceRef.current?.(null))
    })
  }

  async function onDecoded(text: string) {
    // Busy with a scan already — or the camera is up but the checks are not through yet.
    if (busyRef.current || !checksPassedRef.current) return

    // A decode that does not even have the token's shape never leaves the phone. No error, no
    // stopped camera — the next frame is another chance, which is how a scanner should feel. It
    // used to walk the worker through the whole selfie flow and then fail red on the server's
    // «TokenMalformed» (Bibiheybət, 17 cəhd bir səhərdə). Only a STABLE read of the same foreign
    // code earns a hint, and even then the camera keeps running — the right poster is usually a
    // hand's width away.
    if (!looksLikeQrToken(text)) {
      if (foreignRef.current.seen(text)) setForeignQr(true)
      return
    }
    await proceed(text)
  }

  /**
   * Everything after the poster has been read — or, at a QR-less branch, in place of reading one.
   * `token` is '' for QR-less: the server then uses the employee's own branch (Location.QrlessCheckIn).
   * `known` is passed explicitly by the pre-check because it may run before the profile state has
   * rendered; the decoded-QR path reads the latest one.
   */
  async function proceed(token: string, known: MyProfile | null = null) {
    // One scan at a time. «Giriş et» tapped twice before the screen has redrawn, or a second frame
    // of the same poster, must not start a second selfie and a second request.
    if (busyRef.current) return
    busyRef.current = true
    // No reload for a file that would not load while this scan is under way (lib/chunkLoad): its selfie and position
    // live only in memory until it is answered or kept on the phone.
    const release = holdReloads()
    try {
      await scan(token, known)
    } finally {
      release()
    }
  }

  async function scan(token: string, known: MyProfile | null) {
    // From here a closed screen no longer cancels anything: the scan goes on, and its card goes home (show).
    flowRef.current = true
    photoRef.current = null
    timingMark('decoded')
    const me = known ?? profileRef.current
    setQrlessReady(null)
    foreignRef.current.reset()
    setForeignQr(false)
    // The position this scan will be sent with: taken from now on, behind the selfie, instead of
    // being waited for after it (positionForScan).
    refreshPosition()
    // Release the QR (back) camera FIRST — iOS Safari won't open the front camera while another is
    // active. Then show feedback and grab the selfie (check-in only; check-out never captures one).
    await stopCamera()
    // An exempted employee never sees the camera: opening one and then throwing the frame away
    // would only teach everyone watching that the step is skippable.
    // Through the ref, never the `today` of the render this function was made in: the camera's callback
    // is made when the camera starts, and that can now be before today's status has arrived — a stale
    // «loading» here would send a check-in with no photo at all.
    const willPhotograph = todayRef.current.kind === 'none' && me?.photoRequired !== false
    // «Çıxış selfisi» — a check-out's own selfie, where the company has it on. The short way: no intro card, no face
    // pre-check, no retake. Whatever the camera does, the check-out goes — with the photo, or with the reason there is
    // none (photoMissingReason), which the server keeps for the manager.
    const willPhotographExit = !willPhotograph && exitSelfieWanted(me)
    const lastHadNoFace = me?.lastCheckInUnverified === true
    let warm: Promise<MediaStream | null> | null = null
    setExitSelfie(willPhotographExit)
    if (willPhotographExit) {
      photoRef.current = 'wanted'
      warm = openSelfieCamera()
      setPhase('photo')
    } else if (willPhotograph) {
      photoRef.current = 'wanted'
      // The front camera starts opening while the intro is read, so the preview is there on «Hazıram».
      warm = openSelfieCamera()
      // The card is for the first few check-ins and after a faceless photo (lib/selfieIntro). For
      // everybody else the preview itself, with its countdown, is the whole explanation.
      const sub = decodeJwt(getToken() ?? '')?.sub
      if (needsSelfieIntro(sub, lastHadNoFace)) {
        timingNote('intro', true)
        setPhase('intro')
        // Closed on the card: the check-in goes at once, without a photo — not when the card's countdown ends.
        await orLeft(waitForIntro())
        countSelfieIntro(sub)
      }
      setPhase('photo')
    } else {
      setPhase('processing')
    }
    const wantsPhoto = willPhotograph || willPhotographExit
    let photoBase64 = wantsPhoto ? await captureSelfie(warm) : null
    if (wantsPhoto) photoRef.current = photoBase64 ? 'taken' : mountedRef.current ? 'failed' : 'wanted'
    // A check-in that went without its photo says why, in the scan's telemetry: whether old phones lose their selfie
    // to a busy camera was a guess (audit 03.12.2026, P1-9).
    if (wantsPhoto && !photoBase64) timingNote('noPhoto', noPhotoRef.current ?? 'error')
    // …and the exit's reason goes with the scan itself: the manager reads «kamera icazəsi verilmədi», never a blank.
    const photoMissing = willPhotographExit && !photoBase64 ? (noPhotoRef.current ?? 'error') : null

    // Ask on the spot, while they are still standing there with the phone in their hand. Finding out
    // a week later in an audit changes nobody's habit — they don't remember the day, and by then the
    // photo is one of forty. Capped at one retake: a second prompt reads as nagging, and anyone
    // pointing the camera away on purpose has already got the message.
    // The check can take a second or two over a weak connection; leaving the capture screen up would
    // read as "the camera is still working" while nothing is happening.
    if (photoBase64) setPhase('processing')

    // Asked only of somebody whose last photo had no face (owner's decision, 03.12.2026). It cost
    // everybody a paid detection and up to six seconds of «Yoxlanılır…» to catch a few. The audit
    // still looks at every photo after the check-in, so a first faceless one brings the question —
    // and the intro card — to that person's next check-in.
    // The arrival's only: an exit selfie is judged later, on the server, and never holds the person at the door.
    if (willPhotograph && photoBase64 && lastHadNoFace) timingNote('faceCheck', true)
    // Not for a closed screen: nobody is left to retake it, and the detection is paid for.
    if (willPhotograph && photoBase64 && lastHadNoFace && mountedRef.current && (await checkForFace(photoBase64)) === 'noface') {
      if (await askForRetake(photoBase64, 'ask')) {
        setPhase('photo')
        photoBase64 = (await captureSelfie()) ?? photoBase64
        setPhase('processing')
        // The retake is checked too. A second faceless photo is a deliberate one, and letting it
        // through in silence reads as the system giving up — which is how this spread in the first
        // place. No third prompt: they are told what was recorded, and the check-in proceeds.
        if ((await checkForFace(photoBase64)) === 'noface')
          await askForRetake(photoBase64, 'final')
      }
    }

    setPhase('processing')
    await submitScan(token, photoBase64, photoMissing)
    flowRef.current = false
    // Closed meanwhile: the card went to the home screen (show), and there is no screen left to keep up to date. The
    // scan is still measured — with no «card» step, since none was shown here.
    if (!mountedRef.current) {
      void timingSend()
      return
    }
    setPhase('done')
    timingMark('card')
    timingSave()
    // How this scan went, for the numbers nobody had (audit 03.12.2026, P1-5) — anonymous, after the card is up.
    void timingSend()
    // Keep the result on screen: mark done so reloading today's status doesn't restart the camera.
    scanDoneRef.current = true
    void loadTodayStatus()
  }

  /** `photoMissing`: why the exit selfie this scan wanted is not there (null when it is, or none was wanted). */
  async function submitScan(qrToken: string, photoBase64: string | null, photoMissing: string | null = null) {
    // '' is the QR-less check-in — no poster was read, the server uses the employee's own branch.
    const qrless = qrToken === ''
    // Asked for in the background since the poster was read, so this normally answers at once. If the
    // employee revoked the permission between the two, fall back to the same instructions.
    const position = await positionForScan(fenceFor(qrToken))
    if (!position.ok) {
      reportFailure(FAILURE_REASON[position.kind])
      // Closed meanwhile, there is no GPS help to show: the home screen says the scan did not go.
      if (!mountedRef.current) {
        show({ tone: 'red', title: 'Skan göndərilmədi', detail: 'Telefon yerinizi tapmadı.', note: 'Yenidən skan edin.' })
        return
      }
      setGeo({ kind: 'failed', fail: position.kind })
      setResult(null)
      return
    }
    const coords = position.coords
    // How sure the phone is of that position, and — in the Android app — whether a mock-location app supplied it.
    // Both go with the scan, online or queued, and are written on the record for the admin to see (audit 03.12.2026,
    // P1-3 and P1-6). Neither decides anything here, and the mock check is one local read, bounded.
    const place = {
      accuracy: Number.isFinite(coords.accuracy) ? Math.round(coords.accuracy) : undefined,
      mockLocation: (await mockLocationNow()) ?? undefined,
    }

    // One id per tap, sent even on the first (online) try: if the response is lost and the scan is
    // later re-sent from the offline queue, the server de-duplicates on this id instead of recording
    // a second check-in. clientTimestampUtc is only used by the server if the scan syncs offline.
    const clientScanId = crypto.randomUUID()
    const clientTimestampUtc = new Date().toISOString()
    // SEC-003: the newest server time the phone had seen BEFORE this tap — read now, because the online try below may
    // bring a newer one. Travels with the scan if it is queued; the server compares the scan's time with it.
    const serverSeenUtc = lastServerTime()
    // Set once the employee has answered «bəli, çıxıram». Travels with the scan, online or queued —
    // soon after arriving the server takes a check-out only with it (EarlyCheckOutRules).
    let confirmEarlyCheckOut = false
    // «Elastik qrafik»: the answer to the long-session question, once asked — and whether the session began today, when
    // «new» opens nothing: the server refuses it (ForgottenCheckOutToday) and the manager puts the times in.
    let longSession: 'close' | 'new' | null = null
    let longSessionToday = false
    // What the phone believes today is at this moment — read through the ref, never a stale closure.
    const known = todayRef.current

    /** The long-session question closed instead of answered: nothing is sent or kept — only the person can say which. */
    function unanswered() {
      show({
        tone: 'yellow',
        title: 'Skan qeydə alınmadı',
        detail: 'Sual cavabsız qaldı — sessiyanız olduğu kimi açıqdır.',
        note: 'Yenidən skan edib cavab verin.',
        final: true,
      })
    }

    /**
     * Asked and answered: the answer travels with the scan. «new» on a session from an earlier day makes it an arrival,
     * which carries its selfie — taken now, as the phone read the scan as a check-out until the question (N2). On a
     * session begun today «new» opens nothing, and no selfie is taken for it (review, SHOULD-FIX B).
     */
    async function answered(answer: 'close' | 'new', sameDay: boolean) {
      longSession = answer
      longSessionToday = sameDay
      if (answer === 'new' && !sameDay && !photoBase64) photoBase64 = await arrivalSelfie()
      setPhase('processing')
    }

    /** The day stays as it is: they are at work, and said so. */
    function stayed(checkInIso: string | null) {
      show({
        tone: 'green',
        title: 'Girişiniz qüvvədədir',
        detail: checkInIso ? `Giriş saatınız: ${fmtTime(checkInIso, '')}` : undefined,
        note: 'Çıxış qeydə alınmadı. İş bitəndə yenidən skan edin.',
        final: true,
      })
    }

    // Saves the tap on the device — same id, same selfie, same timestamp — so the replay is the SAME
    // scan, not a new one. Shared by every path where the server could not judge the scan: network
    // down, request timed out, or the server itself answering 502/503/504 (a deploy window used to
    // reject these taps outright — the one way a real clock-in could still be lost).
    async function saveLocally(reason: 'network' | 'server') {
      // For the scan's telemetry: kept on the phone, and why. A server that answered left its HTTP status as the result.
      timingNote('queued', true)
      if (reason === 'network') timingNote('result', 'no-network')
      // Soon after a check-in the phone knows about, this tap is a CHECK-OUT. Online the server asks;
      // offline nobody would have — and «did it work?» retries queued here were replayed later as
      // check-outs at 07:44 that closed the day. Ask now, before anything is saved.
      // Inside the double-tap window the server takes no check-out at all — so this card must not
      // announce one. The same words the server's own answer gets online — unless the arrival this tap repeats is
      // itself still on the phone: then «Giriş artıq qeydə alınıb» would be a promise the server has not made
      // (audit 03.12.2026, P0-3). Nothing new is saved either way: it is the same arrival.
      if (known.kind === 'in-progress'
          && Date.parse(clientTimestampUtc) - Date.parse(known.checkInAtUtc) < DOUBLE_TAP_MS) {
        show(known.pending
          ? {
              tone: 'pending',
              title: 'Girişiniz hələ telefondadır',
              detail: `Saat ${fmtTime(known.checkInAtUtc, '')} · hələ serverə çatmayıb`,
              note: 'Təkrar skan lazım deyil. Əlaqə olanda tətbiqi bir dəfə açın — giriş o zaman göndəriləcək.',
              final: true,
            }
          : errorResult(409, { error: 'TooSoonToCheckOut', minutes: 5 }, coords.accuracy))
        return
      }
      if (known.kind === 'in-progress' && !confirmEarlyCheckOut
          && isEarlyCheckOut(known.checkInAtUtc, clientTimestampUtc)) {
        const leaving = await askEarlyCheckOut(known.checkInAtUtc)
        setPhase('processing')
        if (!leaving) {
          stayed(known.checkInAtUtc)
          return
        }
        confirmEarlyCheckOut = true
      }
      // «Elastik qrafik», a session past twelve hours: the server asks «close, or a new arrival?», and a replay cannot be
      // asked — it is refused (ConfirmLongSession), the session stays open, and this card had said the exit was saved
      // (review, SHOULD-FIX B). Asked here, on the phone, as the early-exit question above is; the answer goes with it.
      if (!longSession && known.kind === 'in-progress' && flexibleNow()) {
        const ask = longSessionAsk(known.checkInAtUtc, clientTimestampUtc)
        if (ask) {
          const answer = await askLongSession(known.checkInAtUtc, ask.hours, ask.sameDay)
          if (!answer) {
            unanswered()
            return
          }
          await answered(answer, ask.sameDay)
        }
      }
      // «new» for a session begun today: kept, so its time reaches the Problems screen when it is sent — but it opens
      // nothing, and the card must not call it an arrival.
      const forgottenToday = longSession === 'new' && longSessionToday
      try {
        await enqueueScan({
          clientScanId,
          qrToken,
          deviceFingerprint: getDeviceFingerprint(),
          latitude: coords.latitude,
          longitude: coords.longitude,
          photoBase64: photoBase64 ?? undefined,
          // The exit selfie's reason travels with the kept scan too — sent with it whenever it is sent.
          ...(!photoBase64 && photoMissing ? { photoMissingReason: photoMissing } : {}),
          clientTimestampUtc,
          ...(serverSeenUtc ? { lastServerTimeUtc: serverSeenUtc } : {}),
          queuedAtMs: Date.now(),
          // Stamp WHOSE scan this is. The queue is device storage, not session storage, so on a
          // shared site phone the next person to sign in would otherwise replay this as their own.
          // '?? unknown' rather than undefined: undefined means "queued before this field existed"
          // and is replayable by anyone, so a momentary decode failure must not mint a fresh unowned
          // item and reopen the misattribution this stamp closes.
          employeeId: decodeJwt(getToken() ?? '')?.sub ?? 'unknown',
          ...(confirmEarlyCheckOut ? { confirmEarlyCheckOut: true } : {}),
          // «Elastik qrafik»: the answer already given travels with the scan — an offline replay cannot be asked.
          ...(longSession ? { longSession } : {}),
          ...place,
        })
        // Kept on the phone is not yet recorded, and it must not look or sound like it: it used to get the green
        // tick, the chime and the buzz of a scan the server had accepted (audit 03.12.2026, P0-3 — «server tərəfindən
        // təsdiqlənməmiş əməliyyatı uğurlu giriş kimi göstərmə»). Its own colour, sign and sound now. The words still
        // say it is safe, and say not to scan again — which is what an amber card could otherwise invite.
        savedFeedback()
        show({
          tone: 'pending',
          // Say WHICH it is. «Qeyd olundu ✓» on its own read as «you are checked in» to people who
          // were in fact checking out — or checking in a second time — and they found out a week
          // later on the tabel. When the phone does not know the day, it says so instead of guessing.
          // «Elastik qrafik»: the person's own answer to the long-session question says it better than the day the
          // phone knows — «new» is an arrival after a forgotten check-out, «close» the end of the session.
          title: forgottenToday
            ? 'Skan telefonda saxlanıldı'
            : longSession === 'close' || (!longSession && known.kind === 'in-progress')
              ? 'Çıxış telefonda saxlanıldı'
              : longSession === 'new' || (known.kind === 'none' && !known.unknown)
                ? 'Giriş telefonda saxlanıldı'
                : 'Skan telefonda saxlanıldı',
          detail: `Saat ${fmtTime(clientTimestampUtc, '')} · hələ serverə çatmayıb`,
          // It used to promise «özü göndəriləcək — tətbiqi bağlaya bilərsiniz». There is no
          // background sync: a closed app sends nothing until it is opened again. The truth is one
          // extra tap, so say it — and that the scan is kept on the phone, which is now true.
          note: forgottenToday
            ? `${FORGOTTEN_TODAY_NOTE} Təkrar skan etməyin: skanın vaxtı göndəriləndə rəhbərinizin siyahısına düşəcək.`
            : reason === 'server'
              ? 'Server müvəqqəti əlçatmazdır. Təkrar skan etməyin: tətbiq açıq qalsa, özü yenidən göndərəcək; bağlasanız, sonra bir dəfə açın.'
              : `${whyUnreachable() === 'offline' ? 'İnternet yoxdur.' : 'Serverə qoşulmaq alınmadı.'} Təkrar skan etməyin: əlaqə olanda tətbiqi bir dəfə açın — skan o zaman göndəriləcək. Skan telefonda qalır, silinmir.`,
          final: true,
          photo: photoBase64 ?? undefined,
          ...(longSession !== 'new' && known.kind === 'in-progress' ? { photoLabel: 'Çıxış şəkli' } : {}),
        })
      } catch {
        // Both the scan AND the offline save failed — the worst case, and the one that used to leave
        // no trace at all. Queue a failure report so it reaches the Problems screen once back online.
        reportFailure('NetworkError')
        errorFeedback()
        show({ tone: 'red', title: 'Şəbəkə xətası', detail: 'Serverə qoşulmaq mümkün olmadı.' })
      }
    }

    try {
      // Whatever of this person's is still waiting on the phone goes first, so the server hears the taps in the
      // order they were made (audit 03.12.2026, P0-2). Bounded, and normally an empty queue: one local read.
      await sendOwnQueueFirst(decodeJwt(getToken() ?? '')?.sub ?? null, QUEUE_FIRST_MS)
      // At most twice round: once as tapped, and once more if the server asks «are you leaving?» and
      // the answer is yes. Same id, same photo, same position — it is the same scan.
      for (;;) {
        timingMark('send')
        const { status, data, serverMs } = await apiRequest<ScanResponse>('/api/attendance/scan', {
          method: 'POST',
          // A wedged connection must become a queued scan, not an endless spinner: past this deadline
          // the fetch throws and the catch below saves the tap. The server records in ~40ms — anything
          // near 20s is infrastructure, and the idempotency id makes the later replay safe even if the
          // server DID write before the deadline hit.
          timeoutMs: 20_000,
          body: {
            qrToken,
            deviceFingerprint: getDeviceFingerprint(),
            latitude: coords.latitude,
            longitude: coords.longitude,
            // Omit entirely when there's no photo so the field stays optional on the wire. An exit selfie that was
            // wanted and is not there sends its reason in its place.
            ...(photoBase64 ? { photoBase64 } : photoMissing ? { photoMissingReason: photoMissing } : {}),
            clientScanId,
            ...(confirmEarlyCheckOut ? { confirmEarlyCheckOut: true } : {}),
            ...(longSession ? { longSession } : {}),
            ...place,
          },
        })
        timingMark('answer')
        timingNote('result', data?.action ?? data?.error ?? `HTTP ${status}`)
        // The server's own part of that wait (its Server-Timing) — the rest was the line.
        if (serverMs !== undefined) timingNote('serverMs', Math.round(serverMs))

        // The server did not JUDGE the scan — it was simply not there to answer (deploy window,
        // crashed backend behind the proxy). Same treatment as no network at all.
        if (isServerUnavailable(status)) {
          await saveLocally('server')
          return
        }

        // Checked in not long ago: this scan would close the day, so the server wants a yes first.
        if (status === 409 && data?.error === 'ConfirmEarlyCheckOut' && !confirmEarlyCheckOut) {
          const checkIn = data.checkInAtUtc ?? (known.kind === 'in-progress' ? known.checkInAtUtc : null)
          const leaving = await askEarlyCheckOut(checkIn, data.flexible === true)
          setPhase('processing')
          if (!leaving) {
            stayed(checkIn)
            return
          }
          confirmEarlyCheckOut = true
          continue
        }

        // «Elastik qrafik»: the open session has run long — the end of a long night, or a new arrival after a
        // forgotten check-out. Asked once; the same scan goes back with the answer.
        if (status === 409 && data?.error === 'ConfirmLongSession' && !longSession && data.checkInAtUtc) {
          const answer = await askLongSession(data.checkInAtUtc, data.hours ?? 0, data.sameDay === true)
          // Closed instead of answered: nothing is sent — only the person can say which it was.
          if (!answer) {
            unanswered()
            return
          }
          await answered(answer, data.sameDay === true)
          continue
        }

        if (status === 200 && data?.action === 'CheckIn') {
          successFeedback()
          const face = faceLine(data.faceMatch ?? (qrless ? 'Pending' : undefined))
          show({
            tone: 'green',
            title: 'Giriş qeydə alındı',
            detail: `Saat ${fmtTime(data.checkInAtUtc, '')}${face.tick ? ` · ${face.tick}` : ''}`,
            note: qrless
              ? 'İş bitəndə çıxış üçün yenidən «Çıxış et»ə toxunun.'
              : 'İş bitəndə çıxış üçün yenidən skan edin.',
            // A face that did not verify outranks lateness: it is the rarer and the graver notice, and
            // it is the one the manager will be looking at. Otherwise just tell them they were late (vs
            // their own hours, else the location's) — no reason asked.
            warn: face.warn ?? (data.late ? 'Gecikdiniz' : undefined),
            final: true,
            photo: photoBase64 ?? undefined,
            openDays: data.openDays,
            // Check-in is the moment to ask: they're at work, looking at the screen, and the reminder
            // they're being offered fires later the same day.
            offerPush: true,
          })
          return
        }
        if (status === 200 && data?.action === 'CheckOut') {
          successFeedback()
          // The stretch this closed is closed on the phone too — a night ended here must not read as open the next
          // time there is no signal (SF-2).
          rememberCheckOut(decodeJwt(getToken() ?? '')?.sub ?? null, data)
          // The server says when this stretch began, so the hours worked need no second request —
          // which used to stand between the tap and the green card. An older server does not, yet.
          const minutes = data.checkInAtUtc && data.checkOutAtUtc
            ? minutesBetween(data.checkInAtUtc, data.checkOutAtUtc)
            : data.recordId ? await workedMinutesOf(data.recordId) : undefined
          // «Elastik qrafik» is told apart by the server, which judged the scan: «Sabaha qədər!» is for a day
          // that ends here, and a flexible one does not — see checkOutCardText.
          const text = checkOutCardText({
            flexible: data.flexible === true, qrless, minutes, at: fmtTime(data.checkOutAtUtc, ''),
          })
          show({
            tone: 'green',
            ...text,
            // «Çıxış selfisi»: the company wanted the exit's selfie and none was kept. Said plainly, with what matters
            // more — the check-out itself is recorded. The manager sees why; the person has nothing to do about it.
            ...(data.exitPhotoStored === false ? { note: `${EXIT_PHOTO_MISSING_NOTE} ${text.note}` } : {}),
            // The selfie the server kept for the check, shown back as the arrival's is. Only then: a photo the server did
            // not ask for was dropped unread, and showing it would say it was kept.
            ...(data.exitPhotoStored === true && photoBase64 ? { photo: photoBase64, photoLabel: 'Çıxış şəkli' } : {}),
            warn: data.earlyDeparture ? 'Tez çıxdınız' : undefined,
            final: true,
            // Offered here too — more chances to get it switched on; it self-hides once it is.
            offerPush: true,
          })
          return
        }
        // The server already holds this very scan — its clientScanId is in the ledger — so it was recorded and only an
        // answer was lost on the way. A recorded scan, never an error: it fell through to «QR kod qəbul edilmədi · HTTP
        // 200», and a person told that scans again.
        if (status === 200 && data?.action === 'AlreadyRecorded') {
          successFeedback()
          show(alreadyRecordedCard(data))
          return
        }
        // Recorded, and kept beside the open stretch for a person to decide its exit — never an error, never a retry.
        if (status === 200 && data?.action === 'CheckOutDeferred') {
          successFeedback()
          show(deferredCard(data))
          return
        }
        // The server could not decide what this scan meant and KEPT it for a person (08.12.2026, the owner's rule: no real
        // scan is lost in silence). Said as kept — never as a refusal or an error, and never an invitation to scan again.
        if (data?.kept === true) {
          show(keptCard(data))
          return
        }
        const card = errorResult(status, data, coords.accuracy)
        // The server threw on it (502–504 went to the queue above). A server that throws writes no row of its own, so
        // the phone is the only one that can put this on the admin's Problems screen.
        if (status >= 500) reportFailure('ServerError')
        // A hard rejection (wrong device, inactive account) buzzes so it's felt; soft/yellow states
        // (QR expired, "too soon") stay silent — they aren't failures worth a jolt.
        if (card.tone === 'red') errorFeedback()
        show(
          qrless && data?.error === 'TokenMalformed'
            // The server no longer treats this branch as poster-less (the flag was switched off, or this
            // phone's profile is stale). Named plainly, with the one person who can put it right — the
            // raw code «TokenMalformed» would only tell them the app is broken.
            ? {
                tone: 'red',
                title: 'Bu filialda üz ilə giriş bağlanıb',
                detail: 'Filialın QR-siz giriş ayarı dəyişib.',
                note: 'Rəhbərinizə deyin — ya poster asılmalı, ya da ayar geri açılmalıdır.',
                final: true,
              }
            : qrless ? { ...card, retryLabel: 'Yenidən cəhd et' } : card,
        )
        return
      }
    } catch {
      // No connection, or the 20s deadline fired — instead of failing, save the scan on the device
      // and sync it when the server is reachable again. GPS + selfie were already captured, so
      // nothing is lost; only the round-trip is deferred.
      await saveLocally('network')
    }
  }

  // Only while actually scanning — the QR frame must give way to the selfie preview, not sit behind it.
  // Don't open the camera behind the notification gate — nothing should be filming while the employee
  // is looking at a permission prompt.
  const showCamera =
    pushGate === 'skip' && today.kind !== 'loading' && today.kind !== 'completed' && geo.kind === 'ready' && phase === 'scanning' && !cameraError && !radiusFail && !qrlessReady

  return (
    <div className="relative min-h-screen flex flex-col bg-[#080C14] text-white overflow-hidden selection:bg-blue-500/30">
      {/* QRLog Ambient background light glow */}
      <div className="lite-hide pointer-events-none absolute -top-40 left-1/2 -translate-x-1/2 h-96 w-96 rounded-full bg-blue-600/15 blur-[110px]" />
      <div className="lite-hide pointer-events-none absolute bottom-0 right-0 h-80 w-80 rounded-full bg-indigo-600/10 blur-[130px]" />

      <header className="sticky top-0 z-20 flex items-center justify-between border-b border-white/[0.06] bg-[#080C14]/75 px-5 py-3.5 backdrop-blur-xl">
        <div className="flex items-center gap-2.5">
          <span className="relative flex h-2.5 w-2.5">
            <span className="absolute inline-flex h-full w-full animate-ping rounded-full bg-blue-400 opacity-70" />
            <span className="relative inline-flex h-2.5 w-2.5 rounded-full bg-blue-500" />
          </span>
          <span className="text-sm font-bold tracking-tight text-white">QR Skan</span>
        </div>
        <button
          onClick={() => navigate('/home')}
          className="rounded-full border border-white/10 bg-white/[0.05] px-4 py-1.5 text-xs font-semibold text-slate-300 backdrop-blur-md transition-all hover:bg-white/10 hover:text-white active:scale-95 cursor-pointer"
        >
          Bağla
        </button>
      </header>

      <main className="relative flex-1 flex flex-col items-center justify-center p-4 gap-5">
        {/* Notifications are asked for here, before the scanner — the scan is the only moment an
            employee opens the app, so it's the only moment this can be asked. An overlay rather than a
            branch, so the page underneath is untouched; it steps aside by itself where push cannot work
            (iOS Safari tab, previously refused) rather than blocking someone out of recording work. */}
        {pushGate === 'show' && (
          <div className="absolute inset-0 z-30 flex items-center justify-center bg-slate-950/95 p-4 backdrop-blur-xl">
            <PushGate onDone={() => setPushGate('skip')} />
          </div>
        )}

        {verifying && today.kind !== 'completed' && (
          <ScanChecklist
            checks={checks}
            waitingHint={geoWait === null ? null
              : geoWait > 0 ? `Peyk siqnalı gözlənilir — ${geoWait} san. Açıq yerdə dayanın.`
                : 'Son yoxlama gedir…'}
            onRetry={geoWait !== null && geoWait <= GEO_HELP_LEFT ? () => void runChecks() : undefined}
          />
        )}

        <TodayBanner today={today} asOf={todayAsOf} />

        {/* The server is still being asked what today looks like, and the phone remembers nothing. */}
        {today.kind === 'loading' && !verifying && (
          <p className="text-sm font-medium text-slate-400">Yüklənir…</p>
        )}

        {today.kind === 'completed' && (
          <div className="relative w-full max-w-sm overflow-hidden rounded-3xl border border-blue-500/30 bg-gradient-to-b from-blue-950/80 to-slate-900/90 p-6 text-center text-white shadow-2xl backdrop-blur-2xl">
            {/* A check-out still on the phone is not yet a finished day on the server: no tick for it (P0-3). */}
            <div className="mx-auto mb-3 flex h-14 w-14 items-center justify-center rounded-2xl border border-blue-400/30 bg-blue-500/20 text-2xl font-black text-blue-400 shadow-[0_0_20px_rgba(37,99,235,0.3)]">
              {today.pending ? '⏳' : '✓'}
            </div>
            <h2 className="text-xl font-extrabold text-white">{today.pending ? 'Çıxış telefonda saxlanılıb' : 'Bu gün tamamlandı'}</h2>
            {today.pending && (
              <p className="mt-1 text-xs font-bold text-amber-300">📴 Hələ serverə göndərilməyib — əlaqə olanda göndəriləcək</p>
            )}
            <p className="mt-2 text-sm text-slate-300 font-medium">
              {fmtTime(today.checkInAtUtc, '')} – {fmtTime(today.checkOutAtUtc, '')}
              {' · '}
              <span className="text-blue-400 font-bold">{formatDuration(minutesBetween(today.checkInAtUtc, today.checkOutAtUtc))}</span>
            </p>
            {/* Somebody back at work after the day was finished — or whose shift this screen does not know — is never left
                without a way to record it (08.12.2026, round 2): the scan goes to the server, which opens a stretch by its
                rules or keeps the scan for the manager. Not offered over a check-out still waiting on the phone. */}
            {!today.pending && (
              <button
                type="button"
                onClick={() => {
                  scanAnywayRef.current = true
                  setToday({ kind: 'none', again: true })
                }}
                className="mt-4 w-full rounded-2xl border border-white/15 bg-white/[0.06] px-4 py-2.5 text-sm font-semibold text-slate-200 transition active:scale-[0.98]"
              >
                İşə qayıtmısınız? Yenə skan edin
              </button>
            )}
            {!today.pending && (
              <p className="mt-2 text-xs text-slate-400">
                Skan itməyəcək: sistem onu ya özü yazacaq, ya da saxlayıb rəhbərinizə göstərəcək.
              </p>
            )}
          </div>
        )}

        {phase === 'intro' && (
          <IntroCard
            onReady={() => introSkipRef.current?.()}
            lastUnverified={profile?.lastCheckInUnverified === true}
          />
        )}

        {today.kind !== 'completed' && geo.kind === 'failed' && (
          <GpsHelp kind={geo.fail} onRetry={() => void runChecks()} />
        )}

        {radiusFail && geo.kind === 'ready' && looksApproximate(geo.accuracy) && (
          <PreciseLocationHelp onRetry={() => void runChecks()} />
        )}

        {radiusFail && (
          <div className="relative w-full max-w-sm overflow-hidden rounded-3xl border border-rose-500/30 bg-gradient-to-b from-rose-950/70 to-slate-900/90 p-6 text-center shadow-2xl backdrop-blur-2xl">
            <div className="mx-auto mb-3 flex h-14 w-14 items-center justify-center rounded-2xl border border-rose-500/30 bg-rose-500/20 text-2xl text-rose-400 shadow-[0_0_20px_rgba(244,63,94,0.3)]">
              📍
            </div>
            <h2 className="text-lg font-extrabold text-white">Yeriniz təsdiqlənmədi</h2>
            {/* Same rewrite as the post-scan card (locationCard), and for the same reason: this one
                is shown BEFORE the QR is even read, so it is the first thing a worker standing at
                their post is told. It states what was measured, not a verdict on them, and shows the
                phone's own margin — which is usually the whole explanation. */}
            <p className="mt-2 text-xs font-medium text-slate-300 leading-relaxed">
              Ən yaxın filial <strong className="text-white font-bold">{radiusFail.name}</strong> — təxminən <strong className="text-white font-bold">{radiusFail.distance} m</strong> aralıda göründünüz
              {geo.kind === 'ready' && <> · GPS dəqiqliyi ±{geo.accuracy} m</>}.
            </p>
            <p className="mt-2 text-xs font-medium text-slate-400 leading-relaxed">
              {geo.kind === 'ready' && looksApproximate(geo.accuracy)
                // ±2000 m is the OS blurring the fix on purpose — see looksApproximate. The steps are
                // below; repeating «go outside» here would send them out for nothing.
                ? 'Telefon dəqiq yeri vermir — aşağıdakı ayarı açın.'
                : geo.kind === 'ready' && geo.accuracy > POOR_ACCURACY_METERS
                  ? 'Telefon yerinizi dəqiq tapa bilmir. Açıq havaya çıxıb 10–15 saniyə gözləyin.'
                  : 'İş yerindəsinizsə, açıq yerə çıxıb yenidən yoxlayın.'}
            </p>
            <button
              onClick={() => void runChecks()}
              className="mt-5 w-full rounded-2xl bg-gradient-to-r from-rose-500 to-rose-600 py-3.5 text-sm font-bold text-white shadow-lg shadow-rose-500/25 transition active:scale-[0.98] cursor-pointer"
            >
              Yenidən yoxla
            </button>
            <button
              onClick={scanAnyway}
              className="mt-2 w-full py-2 text-xs font-medium text-slate-400 transition hover:text-white cursor-pointer"
            >
              {profile?.qrlessCheckIn ? 'Yenə də cəhd et' : 'Yenə də skan et'}
            </button>
          </div>
        )}

        {/* The branch the phone is standing at. One line, and it answers the question people used
            to walk away over: "am I allowed to scan here?" — yes, and here is where "here" is. */}
        {showCamera && atBranch && (
          <div className="w-full max-w-sm rounded-2xl border border-emerald-500/30 bg-emerald-500/10 px-4 py-2.5 text-center text-xs font-semibold text-emerald-200 backdrop-blur-md">
            📍 {atBranch} filialındasınız — skan edə bilərsiniz
          </div>
        )}

        {/* No poster here — the one deliberate act a check-in needs is this button. */}
        {qrlessReady && phase === 'scanning' && !result && (
          <div className="relative w-full max-w-sm overflow-hidden rounded-3xl border border-emerald-500/30 bg-gradient-to-b from-emerald-950/60 to-slate-900/90 p-6 text-center shadow-2xl backdrop-blur-2xl">
            <div className="mx-auto mb-3 flex h-14 w-14 items-center justify-center rounded-2xl border border-emerald-500/30 bg-emerald-500/20 text-2xl">
              📍
            </div>
            <h2 className="text-lg font-extrabold text-white">
              {measuredAway
                ? 'Giriş qeydə alınacaq'
                : qrlessReady.outside
                  ? 'Yenə də cəhd edin'
                  : qrlessReady.branch
                    ? `${qrlessReady.branch} filialındasınız`
                    : 'Filialınızın ərazisindəsiniz'}
            </h2>
            <p className="mt-2 text-xs font-medium text-slate-300 leading-relaxed">
              Bu filialda QR posteri yoxdur.{' '}
              {measuredAway
                // The wall is down on purpose. Say the distance anyway — this is the number the whole
                // measurement exists to collect, and hiding it from the person it describes would be
                // the same silence, pointed the other way.
                ? `${measuredAway.name} filialından təxminən ${measuredAway.distance} m aralıda göründünüz. Bu filialda GPS divarı sönülüdür — girişiniz qeydə alınacaq və yeriniz xəritəyə düşəcək.`
                : qrlessReady.outside
                  ? 'Telefon sizi filialdan kənarda göstərdi — son sözü server deyir. Cəhd edə bilərsiniz.'
                  : today.kind === 'none'
                    ? 'Giriş selfi və GPS ilə qeydə alınır.'
                    // The exit selfie is disclosed here too, as on the QR screen — the camera never opens unannounced.
                    : today.kind === 'in-progress' && exitFaceCheck && profile?.photoRequired !== false
                      ? 'Çıxış selfi və GPS ilə qeydə alınır.'
                      : 'Çıxış GPS ilə qeydə alınır.'}
            </p>
            <button
              onClick={() => void proceed('', qrlessReady.me)}
              className="mt-5 w-full rounded-2xl bg-gradient-to-r from-emerald-500 to-teal-600 py-3.5 text-base font-bold text-white shadow-lg shadow-emerald-500/25 transition active:scale-[0.98] cursor-pointer"
            >
              {today.kind === 'none' ? (today.unknown ? 'Qeyd et' : 'Giriş et') : 'Çıxış et'}
            </button>
          </div>
        )}

        {/* A poster branch whose fence only measures: the camera opens as always, and the distance is
            stated rather than swallowed. */}
        {showCamera && measuredAway && (
          <div className="w-full max-w-sm rounded-2xl border border-sky-500/30 bg-sky-500/10 px-4 py-3 text-center text-xs font-medium text-sky-200 backdrop-blur-md">
            {measuredAway.name} filialından ~{measuredAway.distance} m aralıda göründünüz — bu filialda
            GPS divarı sönülüdür, skan qəbul ediləcək.
          </div>
        )}

        {/* The camera opened because the branch fact never arrived — say so, once, under it. */}
        {showCamera && branchUnknown && (
          <div className="w-full max-w-sm rounded-2xl border border-amber-500/30 bg-amber-500/10 px-4 py-3 text-center text-xs font-medium text-amber-200 backdrop-blur-md">
            Filial məlumatı yüklənmədi. Posteriniz yoxdursa, internet qayıdanda yenidən cəhd edin.
          </div>
        )}

        {/* Position obtained, but too coarse to sit comfortably inside a 150 m radius. Scanning is
            still allowed — this only nudges the employee somewhere with a clearer view of the sky. */}
        {showCamera && geo.kind === 'ready' && geo.accuracy > POOR_ACCURACY_METERS && (
          <div className="w-full max-w-sm rounded-2xl border border-amber-500/30 bg-amber-500/10 px-4 py-3 text-center text-xs font-medium text-amber-200 backdrop-blur-md">
            {looksApproximate(geo.accuracy)
              ? <>Telefonda «dəqiq məkan» söndürülüb (±{geo.accuracy} m) — skan rədd edilə bilər. Parametrlər → Tətbiqlər → Chrome → İcazələr → Məkan.</>
              : <>GPS dəqiqliyi zəifdir (±{geo.accuracy} m). Skan işləyəcək, amma açıq yerdə daha dəqiq olar.</>}
          </div>
        )}

        {/* Camera container stays mounted so html5-qrcode can always find it. */}
        <div className={showCamera || cameraEarly ? 'w-full max-w-sm' : 'hidden'}>
          {/* Empty until the camera attaches — held open meanwhile, so «opening» looks like a
              viewfinder warming up and not like a line across the screen. */}
          <div
            id={READER_ID}
            className={`w-full overflow-hidden rounded-3xl border border-white/10 bg-black shadow-2xl ${cameraOpening || cameraSlow ? 'min-h-56' : ''}`}
          />
          {cameraOpening && (
            <p className="mt-3 text-center text-xs font-medium text-slate-400 animate-pulse">Kamera açılır…</p>
          )}
          {/* The same wrong code, frame after frame — they are aiming at a QR that is not ours.
              A hint, not an error: the camera never stops. */}
          {foreignQr && (
            <div className="mt-3 rounded-2xl border border-amber-500/30 bg-amber-500/10 px-4 py-3 text-center text-xs font-medium text-amber-200">
              Bu kod QRLog posterinin kodu deyil — divardakı davamiyyət posterini skan edin
            </div>
          )}
          {/* Asked for the camera, no answer yet. The reader stays up — the same request is still
              wanted, and a permission prompt answered late opens the camera with nothing else to do. */}
          {cameraSlow && (
            <div className="mt-3 rounded-2xl border border-amber-500/30 bg-amber-500/10 px-4 py-3 text-center text-xs font-medium text-amber-200">
              <p>Kamera hələ açılmayıb. İcazə pəncərəsi görünürsə, «İcazə ver» seçin.</p>
              <button
                onClick={() => void startCamera(true)}
                className="mt-3 w-full rounded-xl bg-amber-400 py-3 text-sm font-bold text-slate-950 transition active:scale-[0.98] cursor-pointer"
              >
                Yenidən cəhd et
              </button>
            </div>
          )}
          <p className="text-center text-xs font-medium text-slate-300 mt-3">QR kodu kameraya tutun</p>
          {today.kind === 'none' && (
            <p className="text-center text-[11px] text-slate-500 mt-1">Girişdə şəkil çəkilir</p>
          )}
          {/* Said before the scan, as the arrival's is: the exit selfie is disclosed, never a surprise at the door. */}
          {today.kind === 'in-progress' && exitFaceCheck && profile?.photoRequired !== false && (
            <p className="text-center text-[11px] text-slate-500 mt-1">Çıxışda şəkil çəkilir</p>
          )}
          {/* Flashlight — shown only where the phone actually supports it (see detectTorch). For an
              early-morning scan in winter dark, this is what lets the camera see the poster at all. */}
          {torchAvailable && (
            <button
              onClick={() => void toggleTorch()}
              className={`mt-4 flex w-full items-center justify-center gap-2 rounded-2xl py-3.5 text-sm font-bold transition active:scale-[0.98] cursor-pointer ${
                torchOn ? 'bg-amber-400 text-slate-950 shadow-[0_0_20px_rgba(245,158,11,0.4)]' : 'border border-amber-400/30 bg-white/5 text-amber-300'
              }`}
            >
              🔦 {torchOn ? 'Fənəri söndür' : 'Fənəri yandır'}
            </button>
          )}
        </div>

        {/* Front-camera preview for the check-in selfie. Stays mounted (hidden) so captureSelfie()
            can always read a frame, and is SHOWN while capturing — the photo is disclosed, and an
            employee looking at the lens produces one clean face instead of the queue behind them.
            The circle matches the centre crop frameToJpeg() takes, so what they see is what is kept. */}
        <div className={phase === 'photo' ? 'flex w-full max-w-sm flex-col items-center gap-4' : 'hidden'}>
          <div className="relative h-64 w-52">
            {/* Oval (face-shaped) frame so the employee lines their face up inside it. */}
            <div className="h-full w-full overflow-hidden rounded-[50%] border-2 border-blue-500/40 bg-black shadow-[0_0_35px_rgba(37,99,235,0.3)]">
              <video
                ref={selfieVideoRef}
                className="h-full w-full object-cover"
                // Mirror (selfie) + zoom into the centre so the preview matches the tighter crop.
                style={{ transform: `scaleX(-1) scale(${SELFIE_PREVIEW_ZOOM})` }}
                playsInline
                muted
                autoPlay
              />
            </div>
            {/* Drains only once real frames arrive, so the countdown never runs while the camera is
                still warming up — the employee gets the full PHOTO_HOLD_MS to settle. */}
            <CaptureRing live={photoLive} durationMs={PHOTO_HOLD_MS} />
          </div>

          {photoLive ? (
            <div className="w-full text-center space-y-2">
              {exitSelfie && <p className="text-xs font-bold text-blue-300">Çıxış şəkli</p>}
              <p className="text-xl font-extrabold text-white">Ekrana baxın</p>
              <p className="text-xs font-medium text-slate-300">Üzünüzü ovalın mərkəzinə salın və tərpənməyin</p>
              <CaptureSeconds live={photoLive} />
              {/* Hazır olan dərhal çəksin — gözləməsin. Basmasa, sayğac özü çəkir. */}
              <button
                onClick={() => captureNowRef.current?.()}
                className="group relative mt-2 flex w-full items-center justify-center gap-2 overflow-hidden rounded-2xl bg-gradient-to-r from-blue-600 via-blue-500 to-indigo-600 py-3.5 text-base font-extrabold text-white shadow-[0_4px_25px_rgba(37,99,235,0.4)] transition-all active:scale-[0.98] cursor-pointer"
              >
                <svg className="h-5 w-5" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={2.2} strokeLinecap="round" strokeLinejoin="round">
                  <path d="M23 19a2 2 0 0 1-2 2H3a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h4l2-3h6l2 3h4a2 2 0 0 1 2 2z" />
                  <circle cx="12" cy="13" r="4" />
                </svg>
                <span>Çək</span>
              </button>
            </div>
          ) : (
            <p className="text-sm font-medium text-slate-400 animate-pulse">Kamera hazırlanır…</p>
          )}
        </div>

        {phase === 'recheck' && noFacePhoto && (
          <div className="flex w-full max-w-sm flex-col items-center gap-4">
            <img
              src={noFacePhoto}
              alt=""
              className="h-40 w-40 rounded-2xl object-cover opacity-70"
            />
            {recheckMode === 'ask' ? (
              <>
                <p className="text-xl font-bold text-amber-400">⚠️ Üzünüz görünmür</p>
                <p className="text-center text-base text-slate-300">
                  Şəkildə üz aşkarlanmadı. Kameranı üzünüzə tutub yenidən çəkin.
                </p>
                <button
                  onClick={() => recheckChoiceRef.current?.(true)}
                  className="w-full rounded-2xl bg-white py-4 text-base font-bold text-slate-900"
                >
                  Yenidən çək
                </button>
                {/* Deliberately small and plain, never removed: a dark shift, a cracked lens or a
                    face the detector simply misses must not stop someone recording that they came
                    to work. */}
                <button
                  onClick={() => recheckChoiceRef.current?.(false)}
                  className="text-sm text-slate-400 underline underline-offset-4"
                >
                  Yenə də göndər
                </button>
              </>
            ) : (
              <>
                <p className="text-xl font-bold text-amber-400">Şəkil təsdiqlənmədi</p>
                <p className="text-center text-base text-slate-300">
                  Şəkildə yenə üz görünmür. Girişiniz qeydə alınacaq, lakin{' '}
                  <b className="text-amber-300">təsdiqlənməmiş</b> sayılacaq və rəhbərinizin
                  siyahısında görünəcək.
                </p>
                <button
                  onClick={() => recheckChoiceRef.current?.(false)}
                  className="w-full rounded-2xl bg-white py-4 text-base font-bold text-slate-900"
                >
                  Başa düşdüm
                </button>
              </>
            )}
          </div>
        )}

        {phase === 'confirmOut' && earlyOutCheckIn !== null && (
          <div className="flex w-full max-w-sm flex-col items-center gap-4">
            <p className="text-xl font-bold text-amber-400">Siz artıq işdəsiniz</p>
            <p className="text-center text-base text-slate-300">
              {earlyOutCheckIn
                ? <>Giriş saatınız: <b className="text-white">{fmtTime(earlyOutCheckIn, '')}</b>. </>
                : null}
              Bu skan <b className="text-amber-300">ÇIXIŞ</b> sayılacaq və iş {earlyOutFlexible ? 'sessiyanız' : 'gününüz'} bağlanacaq.
            </p>
            {/* The safe answer is the big one. A «did it work?» retry is by far the commonest reason
                to be here, and a wrong «yes» ends somebody's paid day at eight in the morning. */}
            <button
              onClick={() => earlyOutChoiceRef.current?.(false)}
              className="w-full rounded-2xl bg-white py-4 text-base font-bold text-slate-900"
            >
              Xeyr, işdəyəm
            </button>
            <button
              onClick={() => earlyOutChoiceRef.current?.(true)}
              className="text-sm text-slate-400 underline underline-offset-4"
            >
              Bəli, işdən çıxıram
            </button>
          </div>
        )}

        {phase === 'confirmLong' && longAsk && (
          <div className="flex w-full max-w-sm flex-col items-center gap-4">
            <p className="text-xl font-bold text-amber-400">Sessiyanız {formatHours(longAsk.hours)} saatdır açıqdır</p>
            <p className="text-center text-base text-slate-300">
              {longAsk.sameDay ? 'Bu gün' : 'Dünən'} <b className="text-white">{fmtTime(longAsk.checkIn, '')}</b>-da giriş etmisiniz.
              İndi işi bitirirsiniz?
            </p>
            {/* Two real answers, neither is the «safe» one: a wrong yes pays a night at home, a wrong no leaves a
                worked night at zero. Both are said in full so nobody taps through. */}
            <button
              onClick={() => longChoiceRef.current?.('close')}
              className="w-full rounded-2xl bg-white py-4 text-base font-bold text-slate-900"
            >
              Bəli, işi indi bitirirəm
            </button>
            <button
              onClick={() => longChoiceRef.current?.('new')}
              className="w-full rounded-2xl border border-slate-500 py-4 text-base font-bold text-white"
            >
              Xeyr, çıxışı unutmuşam — indi gəlmişəm
            </button>
            {/* Begun today, «new» opens nothing — said before it is chosen, not after (review, SHOULD-FIX B). */}
            {longAsk.sameDay && (
              <p className="text-center text-xs text-slate-400">{FORGOTTEN_TODAY_NOTE}</p>
            )}
          </div>
        )}

        {phase === 'processing' && (
          <p className="text-lg animate-pulse">Yoxlanılır…</p>
        )}

        {cameraError && <CameraHelp kind={cameraError} onRetry={() => void runChecks()} />}

        {phase === 'done' && result && (
          <ResultCard card={result} onRetry={() => void runChecks()} onClose={() => navigate('/home')} />
        )}
      </main>
      {timingOn && <ScanTimingPanel />}
    </div>
  )
}

// --- capture countdown ------------------------------------------------------

/**
 * Whole seconds left of `durationMs`, counted from the moment `active` turns on — never below 1, as
 * the digit on screen never was.
 *
 * Kept by the small component that shows the digit, and read five times a second rather than on
 * every animation frame: the number changes once a second, and a frame-by-frame state on the scan
 * page itself made the whole page re-render sixty times a second to show it.
 */
function useSecondsLeft(active: boolean, durationMs: number): number {
  const whole = Math.max(1, Math.ceil(durationMs / 1000))
  const [left, setLeft] = useState(whole)

  useEffect(() => {
    if (!active) {
      setLeft(whole)
      return
    }
    const start = performance.now()
    const read = () => setLeft(Math.max(1, Math.ceil((durationMs - (performance.now() - start)) / 1000)))
    read()
    const timer = setInterval(read, 200)
    return () => clearInterval(timer)
  }, [active, durationMs, whole])

  return left
}

/** The intro card with its own countdown — it is on screen for exactly as long as the intro lasts. */
function IntroCard({ onReady, lastUnverified }: { onReady: () => void; lastUnverified: boolean }) {
  const secondsLeft = useSecondsLeft(true, INTRO_MS)
  return <PhotoIntro secondsLeft={secondsLeft} onReady={onReady} lastUnverified={lastUnverified} />
}

/** The digit under the selfie preview. Starts with the first real camera frame, like the ring. */
function CaptureSeconds({ live }: { live: boolean }) {
  const secondsLeft = useSecondsLeft(live, PHOTO_HOLD_MS)
  return <p className="text-4xl font-black tabular-nums text-blue-400">{secondsLeft}</p>
}

/** Oval countdown ring tracing the face frame. An ellipse can't be rotated to start at the top without
 *  distorting its shape, so it's drawn as a path that begins at 12 o'clock; pathLength=1 lets the dash
 *  drain by fraction without computing the perimeter.
 *
 *  The browser animates it (a keyframe that starts when `live` turns on — the first real camera
 *  frame, not mount), so filling the ring costs no script at all while the photo is being taken. */
function CaptureRing({ live, durationMs }: { live: boolean; durationMs: number }) {
  const cx = 104
  const cy = 128
  const rx = 96
  const ry = 120
  // Ellipse as a path, starting at the top, clockwise.
  const d = `M ${cx} ${cy - ry} A ${rx} ${ry} 0 1 1 ${cx} ${cy + ry} A ${rx} ${ry} 0 1 1 ${cx} ${cy - ry}`

  return (
    <svg viewBox="0 0 208 256" className="pointer-events-none absolute inset-0 h-full w-full">
      <style>{'@keyframes capture-ring { from { stroke-dashoffset: 1; } to { stroke-dashoffset: 0; } }'}</style>
      <path d={d} fill="none" stroke="rgba(255,255,255,0.12)" strokeWidth="5" />
      <path
        d={d}
        fill="none"
        stroke="#3b82f6"
        strokeWidth="5"
        strokeLinecap="round"
        pathLength={1}
        strokeDasharray={1}
        strokeDashoffset={1}
        style={live ? { animation: `capture-ring ${durationMs}ms linear forwards` } : undefined}
      />
    </svg>
  )
}

// --- today status banner ----------------------------------------------------

function TodayBanner({ today, asOf }: { today: TodayInfo; asOf: number | null }) {
  if (today.kind === 'loading' || today.kind === 'completed') return null
  // From the phone's memory, not the server: say so, and say how old it is.
  const stale = asOf !== null ? ` · 📴 ${fmtTime(new Date(asOf).toISOString(), '')} məlumatı` : ''
  // The last exit is still on the phone; this scan begins what comes after it.
  const lastOut = today.kind === 'none' && today.lastOut ? ` · 📴 çıxış ${fmtTime(today.lastOut, '')} telefonda gözləyir` : ''
  if (today.kind === 'none' && today.unknown) {
    return (
      <div className="inline-flex items-center gap-2 rounded-full border border-white/[0.08] bg-white/[0.04] px-4 py-1.5 text-xs font-medium text-slate-300 shadow-sm backdrop-blur-md">
        <span className="h-1.5 w-1.5 rounded-full bg-slate-400" />
        <span>
          {today.unknown === 'offline'
            ? '📴 İnternet yoxdur — bugünkü girişiniz yoxlanıla bilmədi'
            : 'Server cavab vermir — bugünkü girişiniz yoxlanıla bilmədi'}
          {lastOut}
        </span>
      </div>
    )
  }
  return (
    <div className="inline-flex items-center gap-2 rounded-full border border-white/[0.08] bg-white/[0.04] px-4 py-1.5 text-xs font-medium text-slate-300 shadow-sm backdrop-blur-md">
      {today.kind === 'none' && (
        <>
          <span className="h-1.5 w-1.5 rounded-full bg-amber-400" />
          <span>{today.again ? 'Günün növbəti hissəsi üçün giriş edin' : 'Bu gün hələ giriş etməmisiniz'}{lastOut}{stale}</span>
        </>
      )}
      {today.kind === 'in-progress' && (
        <>
          {/* Amber while the arrival is only on the phone — green is for what the server has. */}
          <span className={`h-1.5 w-1.5 rounded-full ${today.pending ? 'bg-amber-400' : 'bg-emerald-400 animate-pulse'}`} />
          <span>
            {/* Last night's shift, still open: said as Home's night card says it, so the two screens agree. */}
            {today.night ? '🌙 Gecə növbəsi · ' : ''}
            Giriş: <strong className="text-white font-semibold">{fmtTime(today.checkInAtUtc, '')}</strong>
            {today.night && companyDate(new Date(today.checkInAtUtc)) < todayStr() ? ' (dünən)' : ''}
            {today.pending ? ' (📴 telefonda, göndərilməyi gözləyir)' : ''} — hələ çıxış etməmisiniz{stale}
          </span>
        </>
      )}
    </div>
  )
}

function recordToTodayInfo(record: AttendanceRecord | undefined): TodayInfo {
  if (!record?.checkInAtUtc) return { kind: 'none' }
  // Last night's stretch, still open, which /me/today carries over because a scan now closes it (N2). This scan is its
  // check-out: no selfie, no «İndi şəkil çəkiləcək». It used to be invisible here — /me/today said only «nothing today»
  // — and a night worker checking out in the morning was photographed as if arriving: 48 times on 05.12, 00:00–09:00.
  if (record.carriedOver && !record.checkOutAtUtc) return { kind: 'in-progress', checkInAtUtc: record.checkInAtUtc, night: true }
  if (!record.checkOutAtUtc) return { kind: 'in-progress', checkInAtUtc: record.checkInAtUtc }
  // Closed, but the server would open another stretch now — back at the centre after a field visit,
  // or a split shift's second window. Reading this as «completed» kept the camera shut on exactly the
  // scan the server was waiting for.
  if (record.mayScanAgain) return { kind: 'none', again: true }
  return { kind: 'completed', checkInAtUtc: record.checkInAtUtc, checkOutAtUtc: record.checkOutAtUtc }
}

// --- result card -----------------------------------------------------------

function ResultCard({ card, onRetry, onClose }: { card: Card; onRetry: () => void; onClose: () => void }) {
  // While the notification ask is on screen it owns the primary button — "Bağla" shrinks to a link so
  // the obvious next tap is turning the reminder on, not dismissing it. Never blocks: skipping is
  // always one tap away, because a hard gate would lock out anyone on iOS Safari or who once refused.
  const [askingPush, setAskingPush] = useState(false)
  const isGreen = card.tone === 'green'
  // Kept on the phone: amber like a warning, but an hourglass rather than «!» — it is waiting, nothing is wrong.
  const isPending = card.tone === 'pending'
  const isYellow = card.tone === 'yellow' || isPending

  const icon = isGreen ? '✓' : isPending ? '⏳' : isYellow ? '!' : '✕'

  return (
    <div
      className={`relative w-full max-w-sm overflow-hidden rounded-3xl border p-6 text-center shadow-2xl backdrop-blur-2xl transition-all ${
        isGreen
          ? 'border-emerald-500/30 bg-gradient-to-b from-emerald-950/80 via-slate-900/90 to-slate-900 text-white shadow-[0_25px_50px_rgba(16,185,129,0.15)]'
          : isYellow
          ? 'border-amber-500/30 bg-gradient-to-b from-amber-950/80 via-slate-900/90 to-slate-900 text-white shadow-[0_25px_50px_rgba(245,158,11,0.15)]'
          : 'border-rose-500/30 bg-gradient-to-b from-rose-950/80 via-slate-900/90 to-slate-900 text-white shadow-[0_25px_50px_rgba(244,63,94,0.15)]'
      }`}
    >
      <div
        className={`mx-auto mb-4 flex h-16 w-16 items-center justify-center rounded-2xl text-2xl font-black ${
          isGreen
            ? 'border border-emerald-500/40 bg-emerald-500/20 text-emerald-400 shadow-[0_0_20px_rgba(16,185,129,0.3)]'
            : isYellow
            ? 'border border-amber-500/40 bg-amber-500/20 text-amber-400 shadow-[0_0_20px_rgba(245,158,11,0.3)]'
            : 'border border-rose-500/40 bg-rose-500/20 text-rose-400 shadow-[0_0_20px_rgba(244,63,94,0.3)]'
        }`}
      >
        {icon}
      </div>

      <h2 className="text-2xl font-extrabold tracking-tight text-white">{card.title}</h2>

      {card.warn && (
        <p className="mt-2 inline-block rounded-full border border-amber-500/30 bg-amber-500/15 px-3 py-1 text-xs font-bold text-amber-300">
          {card.warn}
        </p>
      )}
      {card.detail && <p className="mt-2 text-sm font-medium text-slate-200">{card.detail}</p>}
      {card.note && <p className="mt-1 text-xs text-slate-400">{card.note}</p>}

      {/* The running cost of forgetting to check out — shown at the one moment the employee is
          certainly looking at the screen. No auto-close, no reason asked; just the number. */}
      {card.openDays ? (
        <div className="mt-4 rounded-2xl border border-amber-500/20 bg-amber-500/10 p-3.5 text-left">
          <div className="text-xs font-bold text-amber-300">⚠️ {card.openDays} gün çıxış etməmisiniz</div>
          <div className="mt-1 text-[11px] text-slate-300">
            O günlər <strong className="text-white">0 saat</strong> sayılıb. İş bitəndə çıxışı skan etməyi unutmayın.
          </div>
        </div>
      ) : null}

      {/* The moment the employee is certainly looking at the screen — so this is where the checkout
          reminder gets switched on, not in a menu nobody opens. Self-hides once it's on. */}
      {card.offerPush && <PushEnablePrompt dark onShown={setAskingPush} />}

      {/* Showing the photo back closes the loop: the employee sees exactly what was stored. */}
      {card.photo && (
        <img
          src={card.photo}
          alt={card.photoLabel ?? 'Giriş şəkli'}
          className={`mx-auto mt-4 h-20 w-20 rounded-full object-cover ring-2 shadow-lg ${isPending ? 'ring-amber-400/50' : 'ring-emerald-400/50'}`}
        />
      )}

      {/* The only button on a settled result is "close". Anything else invites the second scan. */}
      {card.final ? (
        askingPush ? (
          <button onClick={onClose} className="mt-4 w-full py-2 text-xs font-semibold text-slate-400 underline underline-offset-4 hover:text-white cursor-pointer">
            İndi yox, bağla
          </button>
        ) : (
          <button
            onClick={onClose}
            className="mt-6 flex w-full items-center justify-center rounded-2xl border border-white/10 bg-white/10 hover:bg-white/15 py-3.5 font-bold text-white transition active:scale-[0.98] cursor-pointer"
          >
            Bağla
          </button>
        )
      ) : (
        <button
          onClick={onRetry}
          className="mt-6 flex w-full items-center justify-center rounded-2xl bg-gradient-to-r from-emerald-500 via-teal-500 to-emerald-600 py-3.5 font-bold text-white shadow-lg shadow-emerald-500/25 transition active:scale-[0.98] cursor-pointer"
        >
          {card.retryLabel ?? 'Yenidən skan et'}
        </button>
      )}

      {card.showDeviceChangeLink && (
        <Link
          to="/device-change-request"
          className="mt-3 block w-full rounded-2xl border border-white/10 bg-white/5 hover:bg-white/10 py-3 text-xs font-semibold text-slate-300 transition text-center"
        >
          Bu mənim yeni telefonumdur
        </Link>
      )}

      {/* A rejected scan is the moment support is needed — hand them the assistant right here, with
          the rejection already in the audit log for it to read. Red results only: a success needs no
          help, and one more button on it would just invite a second scan. */}
      {card.tone === 'red' && (
        <Link to="/help" className="mt-3 block w-full py-2 text-sm font-semibold underline opacity-80">
          💬 Kömək al
        </Link>
      )}
    </div>
  )
}

// --- helpers ---------------------------------------------------------------

interface ScanResponse {
  /** «AlreadyRecorded»: this clientScanId was recorded before — see alreadyRecordedCard. «CheckOutDeferred»: recorded,
   *  and kept beside a stretch for a person to decide the exit time — see deferredCard. */
  action?: 'CheckIn' | 'CheckOut' | 'AlreadyRecorded' | 'CheckOutDeferred'
  alreadyProcessed?: boolean
  /** With AlreadyRecorded, from a server that says so: what the earlier send was recorded as, and when. Optional. */
  recordedAction?: 'CheckIn' | 'CheckOut' | 'CheckOutDeferred' | 'KeptForReview'
  /** The server KEPT the scan for a person instead of writing it (KeptScan) — beside the answer an older phone reads. */
  kept?: boolean
  keptScanId?: string
  /** Why it was kept: AfterDayClosed · InsideDay · AfterNightClosed · OutOfOrder · EarlyExitUnconfirmed · … */
  keptReason?: string
  /** With CheckOutDeferred: this scan's time — and the time a person will look at first. */
  scanAtUtc?: string
  proposedCheckOutAtUtc?: string
  recordedAtUtc?: string
  recordId?: string
  status?: string
  // Backend flags: the check-in was late / the check-out early (vs the employee's own hours, else the
  // location's) — the app then asks for a reason (skippable).
  late?: boolean
  earlyDeparture?: boolean
  checkInAtUtc?: string
  checkOutAtUtc?: string
  error?: string
  /** Why a phone the account does not know was refused — beside `error`, never instead of it. */
  cause?: string
  distanceMeters?: number
  minutes?: number
  /** Past days this employee left open (checked in, never out) — each counts as zero hours. */
  openDays?: number
  /** «Elastik qrafik», ConfirmLongSession: how long the open session has run, and whether it began today. */
  hours?: number
  sameDay?: boolean
  /** «Elastik qrafik»: on ConfirmEarlyCheckOut the exit closes a session, not the day; on a CheckOut the card
   *  does not say «Sabaha qədər!». */
  flexible?: boolean
  /** QR-less check-in only: the face verdict decided before this reply
   *  (Ok · Mismatch · NoFace · MultiFace · NoReference · Error). Absent on a poster scan. */
  faceMatch?: string
  faceScore?: number | null
  /** «Çıxış selfisi», on a CheckOut: null/absent where the company does not have it (or the person is exempt); true
   *  when the exit selfie was kept for the check; false when it was not — recorded on the day with its reason. */
  exitPhotoStored?: boolean | null
}

/** The check-out card's line when the exit selfie was wanted and none was kept. */
const EXIT_PHOTO_MISSING_NOTE = 'Çıxış şəkli alınmadı — çıxışınız yenə də qeydə alındı.'

interface MeRecord {
  recordId: string
  checkInAtUtc?: string
  checkOutAtUtc?: string
}

function blobToDataUrl(blob: Blob): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader()
    reader.onloadend = () => resolve(reader.result as string)
    reader.onerror = () => reject(reader.error)
    reader.readAsDataURL(blob)
  })
}

// Resolve once the video has a real frame (videoWidth > 0) plus a brief exposure/focus settle, or
// after a timeout — so an on-demand front-camera capture isn't a black frame.
function waitForVideoFrame(video: HTMLVideoElement, timeoutMs: number): Promise<void> {
  return new Promise((resolve) => {
    const start = performance.now()
    function tick() {
      if (video.videoWidth > 0) {
        setTimeout(resolve, 250)
        return
      }
      if (performance.now() - start >= timeoutMs) {
        resolve()
        return
      }
      requestAnimationFrame(tick)
    }
    tick()
  })
}

function delay(ms: number): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, ms))
}

// Crop the CENTRE of the frame and encode JPEG (Safari's canvas cannot encode WebP — it returns
// null). Bystanders queueing behind the employee sit at the edges of a front-camera frame, so
// discarding the edges is what stops two and three faces landing in a check-in photo.
function frameToJpeg(video: HTMLVideoElement): Promise<string | null> {
  // Largest centred crop with the portrait (face) aspect, zoomed slightly (PHOTO_CROP), so the face
  // fills the frame the way the oval preview showed it. Bystanders sit outside a portrait crop too.
  const aspect = PHOTO_W / PHOTO_H
  const vw = video.videoWidth
  const vh = video.videoHeight
  let cw = vh * aspect
  let ch = vh
  if (cw > vw) {
    cw = vw
    ch = vw / aspect
  }
  cw = Math.round(cw * PHOTO_CROP)
  ch = Math.round(ch * PHOTO_CROP)
  const sx = Math.round((vw - cw) / 2)
  const sy = Math.round((vh - ch) / 2)

  const canvas = document.createElement('canvas')
  canvas.width = PHOTO_W
  canvas.height = PHOTO_H
  const ctx = canvas.getContext('2d')
  if (!ctx) return Promise.resolve(null)
  ctx.drawImage(video, sx, sy, cw, ch, 0, 0, PHOTO_W, PHOTO_H)

  return new Promise((resolve) =>
    canvas.toBlob(
      (blob) => (blob ? blobToDataUrl(blob).then(resolve, () => resolve(null)) : resolve(null)),
      'image/jpeg',
      0.75,
    ),
  )
}

function minutesBetween(startIso: string, endIso: string): number {
  return Math.round((new Date(endIso).getTime() - new Date(startIso).getTime()) / 60_000)
}


// Checkout response carries no duration, so read today's record from /me and compute it.
async function workedMinutesOf(recordId: string): Promise<number | undefined> {
  try {
    const { status, data } = await apiRequest<MeRecord[]>('/api/attendance/me')
    if (status !== 200 || !Array.isArray(data)) return undefined
    const record = data.find((r) => r.recordId === recordId)
    if (!record?.checkInAtUtc || !record.checkOutAtUtc) return undefined
    return minutesBetween(record.checkInAtUtc, record.checkOutAtUtc)
  } catch {
    return undefined
  }
}

/**
 * What the app says when the geofence refused a scan.
 *
 * Its predecessor was one line — «İş yerində deyilsiniz», with a distance under it — and it was the
 * app's worst sentence: a flat contradiction of what the reader could see out of their own eyes,
 * with nothing to do about it. People came to the office to ask what was wrong with them. Measured
 * over five weeks, they were often right to argue: of the taps refused this way, a ninth were
 * inside the fence once the phone's own error margin is allowed for.
 *
 * So the card states the MEASUREMENT rather than a verdict on the person — "you appeared N m away",
 * because that is all the server actually knows — and prints the phone's accuracy beside it. That
 * second number is what makes an impossible reading legible: ±800 m next to "1276 m" explains
 * itself instantly, and points at the one thing the reader can change.
 */
/**
 * What the check-in card says about the face verdict a QR-less check-in returns. A verified face earns
 * a quiet tick on the detail line; only the verdicts the person can act on get the warning pill. None
 * of them changes the outcome — the check-in is already recorded — which is exactly why the words
 * must be plain: «rəhbər görəcək» is the consequence, said to their face.
 */
function faceLine(verdict: string | undefined): { tick?: string; warn?: string } {
  switch (verdict) {
    case 'Ok': return { tick: 'Üz təsdiqləndi ✓' }
    case 'Mismatch': return { warn: 'Üz etalonla uyğun gəlmədi — rəhbər görəcək' }
    case 'NoFace': return { warn: 'Şəkildə üz görünmür' }
    case 'MultiFace': return { warn: 'Şəkildə bir neçə üz var' }
    // The upload worker seeds the reference from this very photo (one clear face was seen in it), so
    // this is news, not a fault.
    case 'NoReference': return { tick: 'İlk şəkliniz nümunə kimi yadda saxlanıldı' }
    // The verdict ran out of its budget inside the request; the worker writes it moments later.
    case 'Pending': return { tick: 'Üz sonra yoxlanacaq' }
    // Nothing to compare — the photo was refused, or the face service is off.
    case 'NotChecked': return { tick: 'Üz yoxlanılmadı' }
    default: return {}
  }
}

function locationCard(distance: number | null | undefined, accuracy?: number): Card {
  // Poor accuracy is the likelier story whenever the phone admits to a wide margin — and a margin
  // wider than the overshoot means the reading cannot decide the question at all.
  const vague = accuracy != null && (accuracy > POOR_ACCURACY_METERS
    || (distance != null && accuracy >= distance / 2))

  const parts = [
    distance != null ? `İş yerindən ~${distance} m göründünüz` : 'Radius xaricində göründünüz',
    accuracy != null ? `GPS dəqiqliyi ±${Math.round(accuracy)} m` : null,
  ].filter(Boolean)

  return {
    tone: 'red',
    title: 'Yeriniz təsdiqlənmədi',
    detail: parts.join(' · '),
    note: looksApproximate(accuracy)
      ? 'Telefonda «dəqiq məkan» söndürülüb: Parametrlər → Tətbiqlər → Chrome → İcazələr → Məkan → «Dəqiq məkandan istifadə». Açıq havada gözləmək kömək etmir.'
      : vague
      ? 'Telefon yerinizi dəqiq tapa bilmir. Açıq havaya çıxın, 10–15 saniyə gözləyin, sonra yenidən cəhd edin.'
      : 'İş yerindəsinizsə, açıq yerə çıxıb yenidən cəhd edin. Yenə alınmasa, rəhbərinizə bildirin — filialın xəritədəki yeri düzəldilməlidir.',
  }
}

/**
 * The server answered AlreadyRecorded: the scan was recorded on an earlier send whose answer never reached the phone.
 * Green, as any recorded scan — never the amber of one kept on the phone, never an error. Said as what and when it was
 * recorded where the server says so (recordedAction, recordedAtUtc); a server that does not yet says only that it was.
 */
function alreadyRecordedCard(data: ScanResponse): Card {
  if (data.recordedAction === 'CheckOutDeferred') return deferredCard({ ...data, scanAtUtc: data.recordedAtUtc })
  if (data.recordedAction === 'KeptForReview') return keptCard({ scanAtUtc: data.recordedAtUtc })
  const what = data.recordedAction === 'CheckIn' ? 'Giriş' : data.recordedAction === 'CheckOut' ? 'Çıxış' : 'Skanınız'
  return {
    tone: 'green',
    title: `${what} qeydə alınıb`,
    detail: data.recordedAtUtc ? `Saat ${fmtTime(data.recordedAtUtc, '')}` : undefined,
    note: 'Bu skan serverə artıq çatmışdı — təkrar skan etməyin.',
    final: true,
  }
}

/**
 * The server recorded the scan but did not let it close the open stretch by itself (08.12.2026, the owner's item 3): the
 * stretch would have run past 28 hours, or the scan came long after the shift's planned end. Nothing was lost and nothing
 * refused — the time waits beside the stretch for a person. Said as recorded, with what happens next, so nobody scans
 * again or thinks the exit is missing.
 */
function deferredCard(data: Pick<ScanResponse, 'scanAtUtc' | 'checkInAtUtc'>): Card {
  return {
    tone: 'green',
    title: 'Skanınız qeydə alındı',
    detail: data.scanAtUtc ? `Saat ${fmtTime(data.scanAtUtc, '')}` : undefined,
    note: (data.checkInAtUtc ? `Girişiniz (${fmtDateTime(data.checkInAtUtc)}) çox uzun açıq qalıb. ` : 'Açıq girişiniz çox uzun qalıb. ')
      + 'Çıxış vaxtını rəhbəriniz təsdiqləyəcək — təkrar skan etməyin.',
    final: true,
  }
}

/**
 * The server could not decide what the scan meant and KEPT it as it came — time, place and selfie — for a person to decide
 * (08.12.2026, the owner's rule: no real scan is lost in silence). Nothing was written on the day and nothing refused: the
 * card says so, with what happens next, so nobody scans again for it. Where the old answer told the person something true
 * («Bu gün tamamlanıb»), it still does.
 */
function keptCard(data: Pick<ScanResponse, 'scanAtUtc' | 'keptReason' | 'checkInAtUtc' | 'minutes'>): Card {
  const at = data.scanAtUtc ? fmtTime(data.scanAtUtc, '') : ''
  const kept = `Bu skan${at ? ` (saat ${at})` : ''} ayrıca saxlanıldı`
  switch (data.keptReason) {
    // A tap inside the five minutes after the arrival (independent audit 09.12.2026, RQ-01): the arrival stands and this
    // is not the exit — the card an older phone shows for «TooSoonToCheckOut» — and the tap is kept in case it was one.
    case 'TooSoonAfterArrival':
      return {
        tone: 'green',
        title: 'Giriş artıq qeydə alınıb',
        detail: `Çıxış üçün ${data.minutes ?? 5} dəqiqədən sonra skan edin.`,
        note: `${kept} — real çıxış idisə, rəhbəriniz yoxlayıb qeyd edəcək.`,
        final: true,
      }
    // An offline scan timed ahead of the server (AUD-13): kept, never written by itself — the phone's clock is wrong.
    case 'ClockAhead':
      return {
        tone: 'yellow',
        title: 'Telefonun saatı səhvdir',
        detail: 'Skanınız saxlanıldı — rəhbəriniz yoxlayıb qeyd edəcək.',
        note: 'Telefonun tarix və saatını düzəldin (Parametrlər → Tarix və saat → avtomatik). Təkrar skan etməyin.',
        final: true,
      }
    case 'AfterDayClosed':
    case 'AfterNightClosed':
    case 'InsideDay':
      return {
        tone: 'yellow',
        title: 'Bu gün tamamlanıb',
        detail: 'Giriş və çıxış artıq qeydə alınıb.',
        note: `${kept} — işə qayıtmısınızsa, rəhbəriniz onu qeyd edəcək. Təkrar skan etməyin.`,
        final: true,
      }
    case 'ForgottenCheckOutToday':
      return {
        tone: 'yellow',
        title: 'Bu günün girişi açıq qalıb',
        detail: data.checkInAtUtc ? `Bu gün ${fmtTime(data.checkInAtUtc, '')}-da etdiyiniz girişin çıxışı qeyd olunmayıb.` : undefined,
        note: `${kept}: rəhbəriniz çıxış vaxtını və indiki gəlişinizi qeyd edəcək. Təkrar skan etməyin.`,
        final: true,
      }
    default:
      return {
        tone: 'yellow',
        title: 'Skanınız saxlanıldı',
        detail: at ? `Saat ${at}` : undefined,
        note: 'Sistem bu skanı özü yaza bilmədi və itirmədi — rəhbəriniz yoxlayıb qeyd edəcək. Təkrar skan etməyin.',
        final: true,
      }
  }
}

// `final` marks the outcomes where scanning again cannot change anything — the day is already
// recorded, or only an admin can unblock the employee. Everything else genuinely is worth retrying
// (walk closer, re-aim at the poster), so those keep the retry button.
function errorResult(status: number, data: ScanResponse | null, accuracy?: number): Card {
  const err = data?.error
  switch (err) {
    case 'OutsideRadius':
      // It used to open «İş yerində deyilsiniz» — the app telling somebody standing at their post
      // that they are not at work, with a distance they could see was absurd and no way to argue.
      // That is the sentence people came to the office confused about. Two things are true at once
      // and the card now says which: the phone may be wrong about WHERE IT IS, or they really are
      // away. Leading with the accuracy is what makes a "1276 m" reading make sense to the person
      // reading it, and it is the half they can actually do something about.
      return locationCard(data?.distanceMeters, accuracy)
    case 'DeviceMismatch':
    case 'NoDeviceBound':
      // The words depend on WHY the phone was refused, which the server sends beside the code.
      return { tone: 'red', final: true, ...deviceRefusalCopy(err, data?.cause) }
    case 'SharedDeviceNotAllowed':
      // Plain and specific: the worker is standing at the poster on someone else's phone. Tell them
      // exactly what is wrong and exactly who fixes it — retrying is what they were doing 75 times.
      return {
        tone: 'red',
        title: 'Bu telefonu işlətmək icazəniz yoxdur',
        detail: 'Bu telefon başqa işçilərə bağlıdır.',
        note: 'Rəhbərinizə deyin — sizə də icazə versinlər. Təkrar skan kömək etməyəcək.',
        final: true,
      }
    case 'DeviceAccountLimit':
      return {
        tone: 'red',
        title: 'Bu telefonda çox hesab var',
        detail: 'Telefona icazə verilən sayda işçi artıq bağlıdır.',
        note: 'Rəhbərinizə deyin. Təkrar skan kömək etməyəcək.',
        final: true,
      }
    case 'TokenExpired':
    case 'TokenReused':
      return { tone: 'yellow', title: 'QR kod köhnəlib', detail: 'Yenidən skan edin.' }
    case 'ClientScanIdConflict':
      // The scan's id was already used — by another person, or for a different scan (another poster, another phone).
      // Nothing was recorded for this tap; a new scan has a new id.
      return { tone: 'red', title: 'Skan qəbul edilmədi', detail: 'Yenidən skan edin.' }
    case 'TooSoonAfterCheckOut':
      // «Elastik qrafik»: the «did it work?» tap right after leaving. Not «the day is over» — another session may
      // start in a few minutes.
      return {
        tone: 'green',
        title: 'Çıxışınız indicə qeydə alınıb',
        detail: `Yeni sessiya üçün ${data?.minutes ?? 5} dəqiqə sonra yenidən skan edin.`,
        final: true,
      }
    case 'ForgottenCheckOutToday':
      // «Elastik qrafik»: this morning's session was never closed, and one day holds one open session. Nothing was
      // guessed — the admin puts in the real exit and this arrival.
      return {
        tone: 'yellow',
        title: 'Bu günün girişi açıq qalıb',
        detail: data?.checkInAtUtc ? `Bu gün ${fmtTime(data.checkInAtUtc, '')}-da etdiyiniz girişin çıxışı qeyd olunmayıb.` : undefined,
        note: 'Rəhbərinizə deyin: çıxış vaxtını və indiki gəlişinizi qeyd etsin. Skanınız qeydiyyatdadır.',
        final: true,
      }
    case 'ConfirmLongSession':
      // Only reached without an answer — i.e. never online (the question is asked); kept so a stray reply reads sensibly.
      return {
        tone: 'yellow',
        title: 'Sessiya uzun müddət açıqdır',
        detail: 'Rəhbərinizə deyin ki, çıxış vaxtını yoxlasın.',
        final: true,
      }
    case 'AlreadyCompleted':
      return {
        tone: 'yellow',
        title: 'Bu gün tamamlanıb',
        detail: 'Giriş və çıxış artıq qeydə alınıb.',
        final: true,
      }
    case 'TooSoonToCheckOut':
      return {
        tone: 'green',
        title: 'Giriş artıq qeydə alınıb',
        detail: `Çıxış üçün ${data?.minutes ?? 5} dəqiqədən sonra skan edin.`,
        note: 'İndi bir şey etmək lazım deyil.',
        final: true,
      }
    case 'EmployeeNotFoundOrInactive':
      return { tone: 'red', title: 'Hesab aktiv deyil', detail: 'Admin ilə əlaqə saxlayın.', final: true }
    case 'LocationNotFound':
    case 'LocationInactive':
      return { tone: 'red', title: 'Məkan tapılmadı', detail: 'Admin ilə əlaqə saxlayın.', final: true }
    default:
      // The server failed on it — a bug of ours, not the poster. It used to fall through to «QR kod qəbul edilmədi»,
      // which sent people to look for a newer poster. Not kept on the phone either: the same request would fail the
      // same way (see isServerUnavailable). Reported, so the admin sees who could not get in.
      if (err === 'ServerError' || status >= 500) {
        return {
          tone: 'red',
          title: 'Serverdə xəta — skan qeydə alınmadı',
          detail: 'Bu, sizin və ya posterin xətası deyil.',
          note: 'Bir az sonra yenidən skan edin. Yenə alınmasa, rəhbərinizə deyin.',
          retryLabel: 'Yenidən cəhd et',
        }
      }
      // QR signature/format failures and anything else — show the reason the backend returned.
      return { tone: 'yellow', title: 'QR kod qəbul edilmədi', detail: err ?? `HTTP ${status}` }
  }
}

/**
 * «Elastik qrafik»: what «new» leads to for a session begun TODAY. One day holds one open session, so the server opens
 * nothing (ForgottenCheckOutToday) — the scan's time goes to the Problems screen and the manager enters the real exit
 * and this arrival. Said on the question and on a card kept on the phone, so neither promises an arrival.
 */
const FORGOTTEN_TODAY_NOTE = 'Bu gün açılmış sessiyada yeni giriş açılmır — rəhbəriniz çıxış vaxtını və gəlişinizi əl ilə qeyd edəcək.'

/**
 * Must the phone ask «close, or new?» itself — the scan cannot reach the server, which would have asked
 * (FlexibleScanRules)? Past twelve hours: yes; past sixteen on a session from an earlier day the server opens a new one
 * without asking. Hours as the server words them, one decimal.
 */
function longSessionAsk(checkInIso: string, tapIso: string): { hours: number; sameDay: boolean } | null {
  const gap = Date.parse(tapIso) - Date.parse(checkInIso)
  if (!(gap > 12 * 3_600_000)) return null
  const sameDay = companyDate(new Date(checkInIso)) === companyDate(new Date(tapIso))
  if (!sameDay && gap > 16 * 3_600_000) return null
  return { hours: Math.round(gap / 360_000) / 10, sameDay }
}

/** «13,5» — hours with at most one decimal, Azerbaijani comma. */
function formatHours(hours: number): string {
  return (Math.round(hours * 10) / 10).toString().replace('.', ',')
}
