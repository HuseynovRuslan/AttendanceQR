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
import { readCameraLog } from './cameraLog'

const FLAG = 'attendanceqr.timing'
const RING = 'attendanceqr.scanTimings'
const KEEP = 8

export type TimingMark =
  | 'open' | 'today' | 'checks' | 'device' | 'position' | 'camera'
  | 'decoded' | 'preview' | 'photo' | 'send' | 'answer' | 'card'

let marks: Partial<Record<TimingMark, number>> = {}
let notes: Record<string, string | number | boolean> = {}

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

function phone(): string {
  try {
    const ua = navigator.userAgent
    const android = /Android [\d.]+(?:; [^;)]+)?/.exec(ua)?.[0]
    const ios = /(iPhone|iPad)[^)]*OS [\d_]+/.exec(ua)?.[0]?.replace(/_/g, '.')
    const memory = (navigator as unknown as { deviceMemory?: number }).deviceMemory
    const lite = document.documentElement.classList.contains('lite')
    return [
      android ?? ios ?? 'kompüter',
      memory ? `${memory} GB` : null,
      navigator.hardwareConcurrency ? `${navigator.hardwareConcurrency} nüvə` : null,
      `yüngül rejim: ${lite ? 'bəli' : 'yox'}`,
    ].filter(Boolean).join(' · ')
  } catch {
    return 'naməlum'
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
  const lines = [
    `QRLog ölçmə · ${new Date().toLocaleString('az-AZ')} · build ${build}`,
    `Telefon: ${phone()}`,
    `Bugünkü vəziyyət məlum oldu: ${ms(between('open', 'today'))}`,
    `Cihaz cavabı: ${ms(between('open', 'device'))}`,
    `GPS: ${ms(between('open', 'position'))}${notes.accuracy !== undefined ? ` (±${notes.accuracy} m${notes.unrefined ? ', içəridə — gözlənilmədi' : ''})` : ''}`,
    `Kamera hazır: ${ms(toCamera)}${notes.earlyCamera ? ' (yoxlamalarla birlikdə açıldı)' : ''}`,
    `Poster tutulana qədər (insan): ${ms(between('camera', 'decoded'))}`,
    `Oxundu → selfi görüntüsü: ${ms(between('decoded', 'preview'))}${notes.intro ? ' (izah ekranı ilə)' : ''}`,
    `Selfi çəkildi: ${ms(between('preview', 'photo'))}`,
    `Şəkil → göndərmə: ${ms(between('photo', 'send'))}${notes.faceCheck ? ' (üz yoxlaması ilə)' : ''}`,
    `Server cavabı: ${ms(between('send', 'answer'))}`,
    `Oxundu → nəticə: ${ms(afterRead)}`,
    `Nəticə: ${notes.result ?? '—'}`,
    `Kamera jurnalı: ${cameraStory()}`,
  ]
  return lines.join('\n')
}

/** Keep this scan's report, for a phone that is only looked at later. */
export function timingSave(): void {
  if (!timingEnabled()) return
  try {
    const kept = JSON.parse(localStorage.getItem(RING) ?? '[]') as unknown
    const ring = Array.isArray(kept) ? (kept as string[]) : []
    ring.push(timingReport())
    localStorage.setItem(RING, JSON.stringify(ring.slice(-KEEP)))
  } catch {
    /* storage full or blocked — the report on screen is what remains */
  }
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
