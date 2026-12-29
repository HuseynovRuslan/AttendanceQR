import { describe, expect, it } from 'vitest'
import { fmtPrior, fmtRange, fmtSpan, fmtStamp, ordinalAz, priorFormError } from './serviceLength'

describe('a length of service, written out', () => {
  it('names the parts that are there, and says zero as a day count', () => {
    expect(fmtSpan({ years: 5, months: 9, days: 15 })).toBe('5 il 9 ay 15 gün')
    expect(fmtSpan({ years: 5, months: 0, days: 0 })).toBe('5 il')
    expect(fmtSpan({ years: 0, months: 1, days: 0 })).toBe('1 ay')
    expect(fmtSpan({ years: 0, months: 0, days: 1 })).toBe('1 gün')
    expect(fmtSpan({ years: 0, months: 0, days: 0 })).toBe('0 gün')
  })

  it('tells «not known» from «none»', () => {
    expect(fmtPrior(null)).toBe('Məlum deyil')
    expect(fmtPrior({ years: 0, months: 0, days: 0, source: 'WorkBook' })).toBe('Yoxdur')
    expect(fmtPrior({ years: 7, months: 2, days: 10, source: 'Emas' })).toBe('7 il 2 ay 10 gün')
  })

  it('writes a work year as Azerbaijani does, by the vowel of the last word', () => {
    expect([1, 2, 3, 4, 5, 6, 7, 8, 9].map(ordinalAz)).toEqual(
      ['1-ci', '2-ci', '3-cü', '4-cü', '5-ci', '6-cı', '7-ci', '8-ci', '9-cu'])
    expect([10, 20, 30, 40, 50, 60, 70, 80, 90].map(ordinalAz)).toEqual(
      ['10-cu', '20-ci', '30-cu', '40-cı', '50-ci', '60-cı', '70-ci', '80-ci', '90-cı'])
    expect([11, 16, 23, 39, 100, 1000].map(ordinalAz)).toEqual(['11-ci', '16-cı', '23-cü', '39-cu', '100-cü', '1000-ci'])
  })

  it('writes dates from their parts, never from Intl', () => {
    expect(fmtRange('2026-03-15', '2027-03-14')).toBe('15.03.2026 – 14.03.2027')
    // 20:30 UTC on the 28th is 00:30 on the 29th in Baku.
    expect(fmtStamp('2026-12-28T20:30:00Z')).toBe('29.12.2026 00:30')
  })
})

describe('the prior service form', () => {
  it('takes whole numbers in range and says what is wrong otherwise', () => {
    expect(priorFormError('7', '2', '10', 60)).toBeNull()
    expect(priorFormError('0', '0', '0', 60)).toBeNull()
    expect(priorFormError('60', '11', '30', 60)).toBeNull()
    expect(priorFormError('', '0', '0', 60)).toBe('İl, ay və günü tam rəqəmlə yazın')
    expect(priorFormError('1.5', '0', '0', 60)).toBe('İl, ay və günü tam rəqəmlə yazın')
    expect(priorFormError('-1', '0', '0', 60)).toBe('İl, ay və günü tam rəqəmlə yazın')
    expect(priorFormError('61', '0', '0', 60)).toBe('İl 60-dan çox ola bilməz')
    expect(priorFormError('0', '12', '0', 60)).toBe('Ay 0–11 arasında olmalıdır — 12 ay bir ildir')
    expect(priorFormError('0', '0', '31', 60)).toBe('Gün 0–30 arasında olmalıdır')
  })
})
