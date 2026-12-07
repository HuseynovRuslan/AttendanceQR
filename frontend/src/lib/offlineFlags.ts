import type { OfflineScanFlag } from '../api/admin'
import { toCompanyInputValue } from './format'

/**
 * SEC-003 — why an offline scan's phone time is in doubt, in the admin's words.
 *
 * The server keeps every offline scan (a crew with no signal must never lose its day) at the time the phone gave, and
 * marks the ones it cannot believe (OfflineScanRules on the server). These are those marks, short enough for a badge;
 * each one has an honest explanation too, which is why they are for a person to look at and never a refusal.
 */
export const OFFLINE_FLAG_LABEL: Record<OfflineScanFlag, string> = {
  ClockBehindServer: 'Telefonun saatı geri çəkilib',
  ClockSkew: 'Telefonun saatı serverdən fərqlidir',
  OnlineSinceScan: 'Arada onlayn skan olub, bu isə gec gəlib',
  LateSync: '24 saatdan gec göndərilib',
}

/** The labels of the flags given — an unknown name (a newer server) is shown as it came, never dropped. */
export function offlineFlagLabels(flags: readonly string[] | null | undefined): string[] {
  return (flags ?? []).map((f) => OFFLINE_FLAG_LABEL[f as OfflineScanFlag] ?? f)
}

/**
 * An instant → «05.12 08:55» in company time. Built from the company wall clock by hand, not through toLocaleString:
 * that one puts a comma in on some runtimes and not others, and this text lands in an Excel cell people search.
 */
export function fmtDayClock(iso: string): string {
  const v = toCompanyInputValue(iso) // YYYY-MM-DDTHH:mm
  return `${v.slice(8, 10)}.${v.slice(5, 7)} ${v.slice(11, 16)}`
}

/**
 * One side of a record, phone time and server time side by side: «08:55 (telefon) · server 07.12 10:02». Only for a
 * side that came from the offline queue — an online side has one time, the server's, and reads as that time alone.
 */
export function phoneVsServer(phoneIso: string | null | undefined, receivedIso: string | null | undefined): string {
  if (!phoneIso) return '—'
  const phone = `${fmtDayClock(phoneIso)} (telefon)`
  return receivedIso ? `${phone} · server ${fmtDayClock(receivedIso)}` : fmtDayClock(phoneIso)
}

/** The parts of a board row this needs — kept narrow so the export and the board share it. */
export interface OfflineSides {
  checkInAtUtc: string | null
  checkOutAtUtc: string | null
  checkInReceivedAtUtc?: string | null
  checkOutReceivedAtUtc?: string | null
  checkInOfflineFlags?: readonly string[] | null
  checkOutOfflineFlags?: readonly string[] | null
}

/**
 * The board's tooltip for an offline record: each side that came from the queue, phone time beside server time, and why
 * it is doubted. Falls back to the old sentence for a row from a backend that does not send the times.
 */
export function offlineTitle(r: OfflineSides): string {
  const lines: string[] = []
  const side = (name: string, at: string | null, received: string | null | undefined, flags: readonly string[] | null | undefined) => {
    if (!at || !received) return
    const why = offlineFlagLabels(flags)
    lines.push(`${name}: ${phoneVsServer(at, received)}${why.length ? ` — ${why.join('; ')}` : ''}`)
  }
  side('Giriş', r.checkInAtUtc, r.checkInReceivedAtUtc, r.checkInOfflineFlags)
  side('Çıxış', r.checkOutAtUtc, r.checkOutReceivedAtUtc, r.checkOutOfflineFlags)
  return ['Oflayn qeydə alınıb — vaxt telefonun saatı ilədir', ...lines].join('\n')
}
