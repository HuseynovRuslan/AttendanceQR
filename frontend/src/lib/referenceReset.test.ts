import { describe, expect, it } from 'vitest'
import { cleanReason, countConfirmed, reasonProblem, REFERENCE_REASON_MAX, resetRefusalText } from './referenceReset'

describe('reference reset rules', () => {
  it('keeps the reason the way the server does', () => {
    expect(cleanReason('  Səhv\n\n üz   düşüb ')).toBe('Səhv üz düşüb')
  })

  it('wants a reason, and not a longer one than the audit row keeps', () => {
    expect(reasonProblem('   \n ')).toBe('Səbəbi yazın')
    expect(reasonProblem('a'.repeat(REFERENCE_REASON_MAX))).toBeNull()
    // Measured after cleaning, as the server measures it: spaces that collapse do not count against it.
    expect(reasonProblem(`  ${'a'.repeat(REFERENCE_REASON_MAX)}    `)).toBeNull()
    expect(reasonProblem('a'.repeat(REFERENCE_REASON_MAX + 1))).toMatch(/300/)
  })

  it('confirms a reset of everyone only with exactly the number shown', () => {
    expect(countConfirmed('12', 12)).toBe(true)
    expect(countConfirmed(' 12 ', 12)).toBe(true)
    expect(countConfirmed('11', 12)).toBe(false)
    expect(countConfirmed('012', 12)).toBe(false)
    expect(countConfirmed('', 12)).toBe(false)
    // Nobody to reset: nothing to confirm.
    expect(countConfirmed('0', 0)).toBe(false)
  })

  it('says why the server refused', () => {
    expect(resetRefusalText('ReasonRequired')).toBe('Səbəbi yazın')
    expect(resetRefusalText('ReasonTooLong')).toMatch(/300/)
    expect(resetRefusalText('ReferenceChanged')).toMatch(/heç nə sıfırlanmadı/)
    expect(resetRefusalText(undefined)).toBe('Referans sıfırlanmadı')
  })
})
