/**
 * What the scan camera did, in order — kept on the phone.
 *
 * «Kamera açılmadı» used to arrive as a telephone call and nothing else: no way to tell a refused
 * permission from a camera that never answered from one that answered and showed black. Every step of
 * a camera session is written down here — asked (`init`), showing (`ready`), refused (`error`), did not
 * answer or showed nothing in time (`timeout`) — together with what the page did about it (`retry`,
 * `lost`, `suspend`, `resume`, `stop`).
 *
 * Two places: the console, for a phone on a cable (`chrome://inspect`), and a short ring in
 * localStorage, because the person holding the phone has usually closed the screen and opened it again
 * by the time anybody looks — the ring survives that. Nothing personal is written: event names,
 * durations, error names and the size of the picture.
 *
 * It can never throw. A private window with no storage, or a full one, loses the ring and nothing else.
 */

export type CameraLogEvent =
  | 'init' | 'ready' | 'error' | 'timeout'
  | 'retry' | 'lost' | 'suspend' | 'resume' | 'stop'

export interface CameraLogEntry {
  /** When, ISO-8601 UTC. */
  t: string
  e: CameraLogEvent
  [detail: string]: unknown
}

const KEY = 'attendanceqr.cameraLog'
/** Enough for several opens of the screen; small enough to read on a phone. */
const KEEP = 60

/** The events that mean something went wrong — louder in the console, so they stand out in a capture. */
const LOUD: ReadonlySet<CameraLogEvent> = new Set(['error', 'timeout', 'lost'])

export function logCamera(event: CameraLogEvent, detail: Record<string, unknown> = {}): void {
  const entry: CameraLogEntry = { ...detail, t: new Date().toISOString(), e: event }
  try {
    if (LOUD.has(event)) console.warn(`[camera] ${event}`, detail)
    else console.info(`[camera] ${event}`, detail)
  } catch {
    /* no console — nothing to do */
  }
  try {
    const ring = readCameraLog()
    ring.push(entry)
    localStorage.setItem(KEY, JSON.stringify(ring.slice(-KEEP)))
  } catch {
    /* private window, or storage full — the console line above is what remains */
  }
}

/** The ring, oldest first. Empty when there is none or it cannot be read. */
export function readCameraLog(): CameraLogEntry[] {
  try {
    const raw = localStorage.getItem(KEY)
    const ring = raw ? (JSON.parse(raw) as unknown) : []
    return Array.isArray(ring) ? (ring as CameraLogEntry[]) : []
  } catch {
    return []
  }
}
