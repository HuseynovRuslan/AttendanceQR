import { describe, expect, it } from 'vitest'
import { deactivatedLine } from './activation'
import { fmtFullDateTime } from './format'

/**
 * Who switched an account off, on the person's card (04.12.2026). Until then nothing recorded it: three accounts at one
 * branch were switched off within two minutes, one of them a person still at work, and nobody could say who had.
 */
describe('the card line for a switched-off account', () => {
  const at = '2026-12-03T16:15:00Z' // 20:15 in Baku

  it('says when, in company time, and by whom', () => {
    expect(deactivatedLine(false, { deactivated: true, atUtc: at, byName: 'Fuad Əliyev', bySupport: false }))
      .toBe(`Deaktiv edilib: ${fmtFullDateTime(at)} · Fuad Əliyev`)
    expect(fmtFullDateTime(at)).toContain('20:15')
  })

  it('names the platform support when it was them — and the company admin whose account they used, if any', () => {
    expect(deactivatedLine(false, { deactivated: true, atUtc: at, byName: null, bySupport: true }))
      .toBe(`Deaktiv edilib: ${fmtFullDateTime(at)} · QRLog dəstəyi`)
    expect(deactivatedLine(false, { deactivated: true, atUtc: at, byName: 'Admin', bySupport: true }))
      .toBe(`Deaktiv edilib: ${fmtFullDateTime(at)} · Admin · QRLog dəstəyi`)
  })

  it('says nothing for an account that is on, or one whose last recorded switch put it back on', () => {
    expect(deactivatedLine(true, { deactivated: true, atUtc: at, byName: 'X', bySupport: false })).toBeNull()
    expect(deactivatedLine(false, { deactivated: false, atUtc: at, byName: 'X', bySupport: false })).toBeNull()
  })

  it('says nothing when the switch was never recorded (before 04.12.2026)', () => {
    expect(deactivatedLine(false, null)).toBeNull()
    expect(deactivatedLine(false, undefined)).toBeNull()
  })
})
