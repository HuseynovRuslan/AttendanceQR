/**
 * «Ölçmə rejimi» — how long each step of a scan took, on the phone that made it.
 *
 * Whether the scan screen is fast was being argued from a desk: a laptop, a fake camera, a GPS that
 * answers in a millisecond. The phones that matter are two gigabytes of memory and a camera that
 * takes three seconds to open, and nobody could say what happened on one of those except «donur».
 * This writes the answer down where the person holding the phone can read it out.
 *
 * Off unless switched on, and switched on per phone: open `/scan?timing=1` once (`?timing=0` to stop).
 * A small ⏱ button then appears on the scan screen; it shows the steps of the last scan with their
 * times, the phone's own description of itself, and the camera's log, and copies the lot as text.
 * Nothing is sent anywhere — it is read off the screen, or pasted into a message by whoever asked.
 *
 * The marks themselves are always taken (a dozen clock readings a scan cost nothing); only the button,
 * the report and the kept history depend on the switch.
 */
import { API_BASE_URL, apiRequest } from '../api/client'
import { readCameraLog } from './cameraLog'
import { platform } from './geo'
import { isIosApp, isNativeApp } from './host'
import { androidFacts, phoneFacts, type AndroidFacts } from './lite'

const FLAG = 'attendanceqr.timing'
const RING = 'attendanceqr.scanTimings'
const KEEP = 8

export type TimingMark =
  | 'open' | 'today' | 'checks' | 'device' | 'position' | 'camera'
  | 'decoded' | 'preview' | 'photo' | 'send' | 'answer' | 'card'

let marks: Partial<Record<TimingMark, number>> = {}
let notes: Record<string, string | number | boolean> = {}
/** Chrome hides the phone's model and Android version from the user agent; asked for once, when it matters. */
let facts: AndroidFacts | null = null
/** The scan on screen has a report in the kept history already. */
let saved = false

const now = (): number => (typeof performance !== 'undefined' ? performance.now() : Date.now())

/** `?timing=1` switches the mode on for this phone, `?timing=0` off. Anything else leaves it alone. */
export function readTimingSwitch(search: string): void {
  try {
    const value = new URLSearchParams(search).get('timing')
    if (value === '1') localStorage.setItem(FLAG, '1')
    else if (value === '0') localStorage.removeItem(FLAG)
  } catch {
    /* no storage — the mode simply stays off */
  }
  if (timingEnabled() && !facts) void androidFacts().then((got) => { facts = got })
}

export function timingEnabled(): boolean {
  try {
    return localStorage.getItem(FLAG) === '1'
  } catch {
    return false
  }
}

/** A new scan begins: the clock starts here. */
export function timingReset(): void {
  marks = { open: now() }
  notes = {}
  saved = false
}

/** The first time a step is reached — a retry inside the same scan does not move it. */
export function timingMark(name: TimingMark): void {
  marks[name] ??= now()
}

export function timingHas(name: TimingMark): boolean {
  return marks[name] !== undefined
}

export function timingNote(key: string, value: string | number | boolean): void {
  notes[key] = value
}

const between = (from: TimingMark, to: TimingMark): number | null =>
  marks[from] !== undefined && marks[to] !== undefined ? Math.round(marks[to]! - marks[from]!) : null

const ms = (value: number | null): string => (value === null ? '—' : `${value} ms`)

/** What the screen made of the day — it is why there may be no camera line at all. */
const DAY: Record<string, string | undefined> = {
  none: 'bu gün giriş yoxdur',
  again: 'əvvəlki seans bağlıdır, yeni giriş gözlənir',
  'in-progress': 'giriş var, çıxış gözlənir',
  completed: 'gün tamamlanıb, kamera açılmır',
}

function phone(): string {
  try {
    const ua = navigator.userAgent
    const android = /Android [\d.]+(?:; [^;)]+)?/.exec(ua)?.[0]
    const ios = /(iPhone|iPad)[^)]*OS [\d_]+/.exec(ua)?.[0]?.replace(/_/g, '.')
    const memory = (navigator as unknown as { deviceMemory?: number }).deviceMemory
    const lite = document.documentElement.classList.contains('lite')
    const told = facts?.version ? [`Android ${facts.version}`, facts.model].filter(Boolean).join('; ') : undefined
    return [
      told ?? android ?? ios ?? 'kompüter',
      memory ? `${memory} GB` : null,
      navigator.hardwareConcurrency ? `${navigator.hardwareConcurrency} nüvə` : null,
      `yüngül rejim: ${lite ? 'bəli' : 'yox'}`,
    ].filter(Boolean).join(' · ')
  } catch {
    return 'naməlum'
  }
}

/** What the phone says about its line — «wifi · 4g · 10 Mbit/s · rtt 150 ms» — or null where it will not say. */
function line(): string | null {
  try {
    const c = (navigator as unknown as { connection?: { type?: string; effectiveType?: string; downlink?: number; rtt?: number } }).connection
    if (!c) return null
    return [
      c.type, c.effectiveType,
      c.downlink ? `${c.downlink} Mbit/s` : null,
      c.rtt ? `rtt ${c.rtt} ms` : null,
    ].filter(Boolean).join(' · ') || null
  } catch {
    return null
  }
}

/**
 * How long this scan's requests took, as the browser measured them: connection, permission request and
 * answer together. The first report from a real phone (03.12.2026) said «cihaz cavabı 3001 ms» and
 * nothing more — the app's own patience running out, not an answer — and nobody could tell a slow
 * server from a slow line. `/version.json` is the same line without the server's work in it: when it
 * is slow too, the line is what is slow.
 */
function requests(): { api: string | null; site: number | null } {
  try {
    const all = performance.getEntriesByType('resource') as PerformanceResourceTiming[]
    // From the moment this screen opened: Home's own requests, made a second before, are not this scan's.
    // The last eight, so that the scan itself, which comes at the end, is never the one left out.
    const api = all
      .filter((e) => e.startTime >= (marks.open ?? 0) - 50 && e.name.startsWith(`${API_BASE_URL}/api/`))
      .map((e) => `${new URL(e.name).pathname.split('/').slice(-2).join('/')} ${Math.round(e.duration)}`)
    const site = all.filter((e) => new URL(e.name).pathname === '/version.json').pop()
    return { api: api.length > 0 ? api.slice(-8).join(' · ') : null, site: site ? Math.round(site.duration) : null }
  } catch {
    return { api: null, site: null }
  }
}

/** The camera's own account of itself, newest last: «init → ready 812 → stop». */
function cameraStory(): string {
  const entries = readCameraLog().slice(-10)
  if (entries.length === 0) return 'boş'
  return entries.map((e) => {
    const took = typeof e.ms === 'number' ? ` ${Math.round(e.ms)}` : ''
    const why = typeof e.kind === 'string' ? ` ${e.kind}` : typeof e.phase === 'string' ? ` ${e.phase}` : ''
    return `${e.e}${why}${took}`
  }).join(' → ')
}

/**
 * The scan as a few lines of text. «Sistem» is the time the app itself took: from the screen opening
 * to the camera being ready, plus from the poster being read to the result — less the photo's own
 * countdown and any card the person was reading, which are not waits the app can shorten.
 */
export function timingReport(): string {
  const build = typeof __BUILD_ID__ === 'string' ? __BUILD_ID__ : 'dev'
  const toCamera = between('open', 'camera')
  const afterRead = between('decoded', 'card')
  const net = requests()
  const day = DAY[String(notes.day)]
  const lines = [
    `QRLog ölçmə · ${new Date().toLocaleString('az-AZ')} · build ${build}`,
    `Telefon: ${phone()}`,
    `İnternet: ${line() ?? 'telefon demir'}`,
    `İnternetin cavabı (version.json): ${ms(net.site)}`,
    `API sorğuları (ms): ${net.api ?? '—'}`,
    `Bugünkü vəziyyət məlum oldu: ${ms(between('open', 'today'))}${notes.todayFallback ? ' (server cavab vermədi, telefonun yaddaşı)' : ''}${day ? ` (${day})` : ''}`,
    `Cihaz cavabı: ${notes.deviceLate ? '3 saniyə ərzində gəlmədi' : ms(between('open', 'device'))}`,
    `GPS: ${ms(between('open', 'position'))}${notes.accuracy !== undefined ? ` (±${notes.accuracy} m${notes.unrefined ? ', içəridə — gözlənilmədi' : ''})` : ''}`,
    `Kamera hazır: ${ms(toCamera)}${notes.earlyCamera ? ' (yoxlamalarla birlikdə açıldı)' : ''}`,
    `Poster tutulana qədər (insan): ${ms(between('camera', 'decoded'))}`,
    `Oxundu → selfi görüntüsü: ${ms(between('decoded', 'preview'))}${notes.intro ? ' (izah ekranı ilə)' : ''}`,
    `Selfi çəkildi: ${ms(between('preview', 'photo'))}${notes.noPhoto ? ` (şəkil yoxdur: ${notes.noPhoto})` : ''}`,
    `Şəkil → göndərmə: ${ms(between('photo', 'send'))}${notes.faceCheck ? ' (üz yoxlaması ilə)' : ''}`,
    `Server cavabı: ${ms(between('send', 'answer'))}`,
    `Oxundu → nəticə: ${ms(afterRead)}`,
    `Nəticə: ${notes.result ?? '—'}`,
    `Kamera jurnalı: ${cameraStory()}`,
  ]
  return lines.join('\n')
}

/** One scan as numbers — what the server keeps of it (TelemetryController). Nothing in it says who. */
export interface ScanTelemetryBody {
  build: string
  platform: string
  model?: string
  osVersion?: string
  memoryGb?: number
  network?: string
  outcome?: string
  totalMs?: number
  serverMs?: number
  steps: Record<string, number>
  flags?: string
  noPhotoReason?: string
}

/** Notes that are simply «this happened» — sent as one comma list. */
const FLAG_NOTES = ['earlyCamera', 'intro', 'faceCheck', 'unrefined', 'todayFallback', 'deviceLate', 'queued']

/** This scan as numbers, read NOW: the next scan screen resets the marks, and the send below is not instant. */
export function timingSummary(): ScanTelemetryBody {
  const steps: Record<string, number> = {}
  const put = (name: string, value: number | null) => { if (value !== null && value >= 0) steps[name] = value }
  put('today', between('open', 'today'))
  put('device', between('open', 'device'))
  put('position', between('open', 'position'))
  put('camera', between('open', 'camera'))
  put('poster', between('camera', 'decoded'))
  put('preview', between('decoded', 'preview'))
  put('photo', between('preview', 'photo'))
  put('send', between(marks.photo !== undefined ? 'photo' : 'decoded', 'send'))
  put('answer', between('send', 'answer'))
  put('card', between('decoded', 'card'))
  const flags = FLAG_NOTES.filter((f) => notes[f] === true)
  try {
    if (document.documentElement.classList.contains('lite')) flags.push('lite')
  } catch { /* no document: no flag */ }
  const memory = (navigator as unknown as { deviceMemory?: number }).deviceMemory
  return {
    build: typeof __BUILD_ID__ === 'string' ? __BUILD_ID__ : 'dev',
    // 'ios-app' for the iPhone app, so its scan times are never counted as the Android app's.
    platform: isIosApp() ? 'ios-app' : isNativeApp() ? 'android-app' : platform(),
    ...(typeof memory === 'number' ? { memoryGb: memory } : {}),
    ...(line() ? { network: line()! } : {}),
    ...(notes.result !== undefined ? { outcome: String(notes.result) } : {}),
    ...(steps.card !== undefined ? { totalMs: steps.card } : {}),
    ...(typeof notes.serverMs === 'number' ? { serverMs: notes.serverMs } : {}),
    steps,
    ...(flags.length > 0 ? { flags: flags.join(',') } : {}),
    ...(typeof notes.noPhoto === 'string' ? { noPhotoReason: notes.noPhoto } : {}),
  }
}

/**
 * Send this scan's numbers to the server — audit 03.12.2026, P1-5 («Production-da ölçmə yoxdur»); the owner's answer
 * (04.12.2026): «Bəli, adsız». The build, the kind of phone, the line, each step's milliseconds and how it ended; not
 * who — no name, no id, no position, no photo. Once per scan, after its card is up; never retried and never in the
 * way: whatever goes wrong here, the scan was recorded long before.
 */
export async function timingSend(): Promise<void> {
  const body = timingSummary()
  try {
    await apiRequest('/api/telemetry/scan', { method: 'POST', body: { ...body, ...(await phoneFacts()) }, timeoutMs: 10_000 })
  } catch {
    /* no line: this scan simply goes unmeasured */
  }
}

/** Keep this scan's report, for a phone that is only looked at later. */
export function timingSave(): void {
  if (!timingEnabled()) return
  saved = true
  try {
    const kept = JSON.parse(localStorage.getItem(RING) ?? '[]') as unknown
    const ring = Array.isArray(kept) ? (kept as string[]) : []
    ring.push(timingReport())
    localStorage.setItem(RING, JSON.stringify(ring.slice(-KEEP)))
  } catch {
    /* storage full or blocked — the report on screen is what remains */
  }
}

/**
 * The last scans before the one on screen, newest first. The newest saved report IS the one on screen
 * when a scan has just been made — and is not when the screen was only opened and looked at: on
 * 03.12.2026 that dropped the one check-in that had worked from the text its owner sent.
 */
export function timingEarlier(count = 2): string[] {
  const all = timingHistory()
  return (saved ? all.slice(0, -1) : all).slice(-count).reverse()
}

/** Earlier scans' reports, oldest first. */
export function timingHistory(): string[] {
  try {
    const kept = JSON.parse(localStorage.getItem(RING) ?? '[]') as unknown
    return Array.isArray(kept) ? (kept as string[]) : []
  } catch {
    return []
  }
}
