import { describe, expect, it } from 'vitest'
import { OFFLINE_FLAG_LABEL, offlineFlagLabels, offlineTitle, phoneVsServer } from './offlineFlags'

describe('offlineFlags (SEC-003)', () => {
  it('labels every flag the server sends, in Azerbaijani', () => {
    expect(offlineFlagLabels(['ClockBehindServer', 'LateSync'])).toEqual([
      OFFLINE_FLAG_LABEL.ClockBehindServer, OFFLINE_FLAG_LABEL.LateSync,
    ])
    for (const label of Object.values(OFFLINE_FLAG_LABEL)) expect(label).not.toMatch(/[A-Z][a-z]+[A-Z]/)
  })

  it('shows an unknown flag from a newer server as it came, never drops it', () => {
    expect(offlineFlagLabels(['SomethingNew'])).toEqual(['SomethingNew'])
    expect(offlineFlagLabels(null)).toEqual([])
  })

  it('puts the phone time beside the server time, in Baku time', () => {
    // 04:55Z = 08:55 Baku on the 5th; received 06:02Z = 10:02 Baku on the 7th.
    expect(phoneVsServer('2026-12-05T04:55:00Z', '2026-12-07T06:02:00Z'))
      .toBe('05.12 08:55 (telefon) · server 07.12 10:02')
  })

  it('an online side has one time — the server’s — and is not called «telefon»', () => {
    expect(phoneVsServer('2026-12-05T04:55:00Z', null)).toBe('05.12 08:55')
    expect(phoneVsServer(null, null)).toBe('—')
  })

  it('the board tooltip lists only the offline sides, with their reasons', () => {
    const title = offlineTitle({
      checkInAtUtc: '2026-12-05T04:55:00Z',
      checkInReceivedAtUtc: '2026-12-07T06:02:00Z',
      checkInOfflineFlags: ['LateSync'],
      checkOutAtUtc: '2026-12-05T14:00:00Z',
      checkOutReceivedAtUtc: null,
    })
    expect(title.split('\n')).toEqual([
      'Oflayn qeydə alınıb — vaxt telefonun saatı ilədir',
      `Giriş: 05.12 08:55 (telefon) · server 07.12 10:02 — ${OFFLINE_FLAG_LABEL.LateSync}`,
    ])
  })

  it('a row from an older backend keeps the old sentence alone', () => {
    expect(offlineTitle({ checkInAtUtc: '2026-12-05T04:55:00Z', checkOutAtUtc: null }))
      .toBe('Oflayn qeydə alınıb — vaxt telefonun saatı ilədir')
  })
})
