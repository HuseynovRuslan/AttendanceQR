// What became of a scan whose screen was closed before it was finished.
//
// «Bağla» — or the back button — after the poster has been read does not cancel the check-in (owner's decision,
// 04.12.2026): the scan goes on, but without anything only the screen could do. No camera is opened and no photo
// is taken once the person has left it (audit 03.12.2026, P0-1: a selfie used to be taken of whatever was in front
// of the phone after they had gone), and no question is asked that nobody is there to answer.
//
// The card the person would have seen is kept here for the home screen, so they learn what happened — recorded,
// refused, or kept on the phone — instead of guessing and scanning a second time. It belongs to this sitting, and a
// reopened app asks the server about the day anyway — but a reload is not a new sitting: the reload into a new build
// waits for a scan under way and then comes at once, and with the card in memory only, a refusal («Yeriniz
// təsdiqlənmədi») went with it, unseen (Faza 1.1 re-review). So a finished card is also kept in the tab's
// sessionStorage. A scan still on its way is not: it does not survive a reload, and «göndərilir» would never end.

/** The part of a result card the home screen repeats. */
export interface LeftScanCard {
  tone: 'green' | 'red' | 'yellow' | 'pending'
  title: string
  detail?: string
  note?: string
  warn?: string
}

export interface LeftScan {
  employeeId: string | null
  atMs: number
  /** Null while the scan is still on its way. */
  card: LeftScanCard | null
  /** The check-in photo was not taken because the screen was closed before it. */
  noPhoto: boolean
}

/** Fired on the window whenever the kept outcome changes. */
export const LEFT_SCAN_CHANGED = 'qrlog:left-scan-changed'

/** Past this an outcome is no longer news. */
export const LEFT_SCAN_KEEP_MS = 30 * 60_000

let kept: LeftScan | null = null

/** Where a finished card waits out a reload of the page (this tab only). */
const STORE_KEY = 'attendanceqr.leftScan'

/** Keep a finished card for after a reload — or forget whatever was kept. Best-effort: private mode keeps memory only. */
function store(item: LeftScan | null): void {
  try {
    if (item?.card) sessionStorage.setItem(STORE_KEY, JSON.stringify(item))
    else sessionStorage.removeItem(STORE_KEY)
  } catch {
    /* no storage: the card lives as long as the page */
  }
}

/** The card kept before the page was reloaded, if any. */
function stored(): LeftScan | null {
  try {
    const raw = sessionStorage.getItem(STORE_KEY)
    const item = raw ? (JSON.parse(raw) as LeftScan) : null
    return item && item.card && typeof item.atMs === 'number' ? item : null
  } catch {
    return null
  }
}

function changed(): void {
  if (typeof window !== 'undefined') window.dispatchEvent(new Event(LEFT_SCAN_CHANGED))
}

/** The screen was closed with this person's scan still under way. */
export function noteLeftScanSending(employeeId: string | null, noPhoto: boolean): void {
  kept = { employeeId, atMs: Date.now(), card: null, noPhoto }
  store(null)
  changed()
}

/** The scan finished after its screen was closed: this is what it would have shown. */
export function handOverLeftScan(employeeId: string | null, card: LeftScanCard, noPhoto: boolean): void {
  const { tone, title, detail, note, warn } = card
  kept = { employeeId, atMs: Date.now(), card: { tone, title, detail, note, warn }, noPhoto }
  store(kept)
  changed()
}

/** The kept outcome, if it is this person's and still recent. */
export function leftScanFor(employeeId: string | null, nowMs: number = Date.now()): LeftScan | null {
  const item = kept ?? stored()
  if (!item || item.employeeId !== employeeId || nowMs - item.atMs > LEFT_SCAN_KEEP_MS) return null
  return item
}

export function dismissLeftScan(): void {
  kept = null
  store(null)
  changed()
}
