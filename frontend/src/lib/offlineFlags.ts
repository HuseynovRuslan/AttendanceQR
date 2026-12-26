import type { DayBlockSpan, OfflineScanFlag } from '../api/admin'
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

/** A whole board row as far as offline goes: its first stretch (the row's own fields) and, on a split day, every stretch. */
export interface OfflineDay extends OfflineSides {
  wasOffline?: boolean
  offlineNeedsReview?: boolean
  blockSpans?: readonly DayBlockSpan[] | null
}

/**
 * The stretches of a split day, when the server says per stretch whether it came from the offline queue — else null:
 * an ordinary day (the row's own fields say it all), or an older server that sends the two times alone.
 */
export function offlineBlocks(r: { blockSpans?: readonly DayBlockSpan[] | null }): readonly DayBlockSpan[] | null {
  const blocks = r.blockSpans
  if (!blocks || blocks.length < 2) return null
  return blocks.some((b) => typeof b.wasOffline === 'boolean') ? blocks : null
}

/**
 * Whether ANY stretch of the day came from the offline queue, and whether any doubtful one is still unchecked. The row's
 * own wasOffline/offlineNeedsReview are the FIRST stretch's, so on a split day an evening block synced two days late
 * behind an ordinary morning one read as an ordinary day.
 */
export function dayOffline(r: OfflineDay): { offline: boolean; doubt: boolean } {
  const blocks = offlineBlocks(r)
  return {
    offline: !!r.wasOffline || (blocks?.some((b) => !!b.wasOffline) ?? false),
    doubt: !!r.offlineNeedsReview || (blocks?.some((b) => !!b.offlineNeedsReview) ?? false),
  }
}

/**
 * The board's tooltip for an offline record: each side that came from the queue, phone time beside server time, and why
 * it is doubted — on a split day, every stretch's. Falls back to the old sentence for a row from a backend that does
 * not send the times.
 */
export function offlineTitle(r: OfflineDay): string {
  const lines: string[] = []
  const side = (
    name: string, at: string | null, received: string | null | undefined, flags: readonly string[] | null | undefined,
    checked = false,
  ) => {
    if (!at || !received) return
    const why = offlineFlagLabels(flags)
    const done = checked && why.length ? ' (yoxlanılıb)' : ''
    lines.push(`${name}: ${phoneVsServer(at, received)}${why.length ? ` — ${why.join('; ')}` : ''}${done}`)
  }
  const blocks = offlineBlocks(r)
  if (blocks) {
    blocks.forEach((b, i) => {
      if (!b.wasOffline) return
      const before = lines.length
      // A doubtful stretch somebody already checked says so — the badge above is about the ones nobody has.
      const checked = !b.offlineNeedsReview
      side(`${i + 1}. blok, giriş`, b.inAtUtc, b.inReceivedAtUtc, b.inOfflineFlags, checked)
      side(`${i + 1}. blok, çıxış`, b.outAtUtc, b.outReceivedAtUtc, b.outOfflineFlags, checked)
      // A record from before the per-side times: it is known to be offline, not which side or when it arrived.
      if (lines.length === before) lines.push(`${i + 1}. blok: oflayn`)
    })
  } else {
    side('Giriş', r.checkInAtUtc, r.checkInReceivedAtUtc, r.checkInOfflineFlags)
    side('Çıxış', r.checkOutAtUtc, r.checkOutReceivedAtUtc, r.checkOutOfflineFlags)
  }
  return ['Oflayn qeydə alınıb — vaxt telefonun saatı ilədir', ...lines].join('\n')
}
