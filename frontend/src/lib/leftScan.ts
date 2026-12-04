// What became of a scan whose screen was closed before it was finished.
//
// «Bağla» — or the back button — after the poster has been read does not cancel the check-in (owner's decision,
// 04.12.2026): the scan goes on, but without anything only the screen could do. No camera is opened and no photo
// is taken once the person has left it (audit 03.12.2026, P0-1: a selfie used to be taken of whatever was in front
// of the phone after they had gone), and no question is asked that nobody is there to answer.
//
// The card the person would have seen is kept here for the home screen, so they learn what happened — recorded,
// refused, or kept on the phone — instead of guessing and scanning a second time. Kept in memory only: it belongs to
// this sitting, and a reopened app asks the server about the day anyway.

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

function changed(): void {
  if (typeof window !== 'undefined') window.dispatchEvent(new Event(LEFT_SCAN_CHANGED))
}

/** The screen was closed with this person's scan still under way. */
export function noteLeftScanSending(employeeId: string | null, noPhoto: boolean): void {
  kept = { employeeId, atMs: Date.now(), card: null, noPhoto }
  changed()
}

/** The scan finished after its screen was closed: this is what it would have shown. */
export function handOverLeftScan(employeeId: string | null, card: LeftScanCard, noPhoto: boolean): void {
  const { tone, title, detail, note, warn } = card
  kept = { employeeId, atMs: Date.now(), card: { tone, title, detail, note, warn }, noPhoto }
  changed()
}

/** The kept outcome, if it is this person's and still recent. */
export function leftScanFor(employeeId: string | null, nowMs: number = Date.now()): LeftScan | null {
  if (!kept || kept.employeeId !== employeeId || nowMs - kept.atMs > LEFT_SCAN_KEEP_MS) return null
  return kept
}

export function dismissLeftScan(): void {
  kept = null
  changed()
}
