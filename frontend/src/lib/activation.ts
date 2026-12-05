import type { ActivationChange } from '../api/admin'
import { fmtFullDateTime } from './format'

/**
 * «Deaktiv edilib: 03.12.2026 20:15 · Fuad Əliyev» — who switched the account off, and when.
 *
 * Until 04.12.2026 nothing recorded it: three accounts at one branch were switched off within two minutes, one of
 * them a person still at work the next day, and nobody could say who had done it. Null when the card has nothing
 * to say — an active account, or one switched off before the switch was recorded.
 */
export function deactivatedLine(isActive: boolean, change: ActivationChange | null | undefined): string | null {
  if (isActive || !change?.deactivated) return null
  const who = [change.byName, change.bySupport ? 'QRLog dəstəyi' : null].filter(Boolean).join(' · ')
  return `Deaktiv edilib: ${fmtFullDateTime(change.atUtc)}${who ? ` · ${who}` : ''}`
}
