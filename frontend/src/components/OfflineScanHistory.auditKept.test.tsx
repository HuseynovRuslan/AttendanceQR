// @vitest-environment jsdom
import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'

/**
 * «Oflayn skanlarım» for the scans the server now keeps instead of refusing (independent audit 09.12.2026): a tap inside
 * the five minutes after an arrival (RQ-01) and a scan from a phone whose clock ran ahead (AUD-13). Each says why, and
 * reads as kept — never red, never «Qəbul edilmədi».
 */
const world = vi.hoisted(() => ({ settled: [] as unknown[] }))

vi.mock('../auth/AuthContext', () => ({ useAuth: () => ({ employeeId: 'e1' }) }))
vi.mock('../lib/offlineQueue', async (original) => ({
  ...(await original<typeof import('../lib/offlineQueue')>()),
  scansFor: async () => [],
  archivedScans: async () => world.settled,
  orphanedScans: async () => ({ waiting: [], lost: [] }),
}))

import { OfflineScanHistory } from './OfflineScanHistory'

const scan = (id: string, at: string) => ({
  clientScanId: id, qrToken: 't', deviceFingerprint: 'd1', latitude: 40.4, longitude: 49.8,
  clientTimestampUtc: at, queuedAtMs: Date.parse(at), employeeId: 'e1',
})

afterEach(cleanup)

describe('the offline scan list, a scan the server kept', () => {
  it('inside the five minutes after the arrival: not taken as the exit, kept', async () => {
    world.settled = [{ ...scan('soon', '2026-12-04T05:03:00Z'), outcome: 'kept', code: 'TooSoonToCheckOut', reason: 'TooSoonAfterArrival', settledAtMs: 1 }]
    render(<OfflineScanHistory />)

    const kept = await screen.findByText('⏳ Girişdən az sonra idi — çıxış sayılmadı; saxlanıldı, rəhbəriniz yoxlayacaq')
    expect(kept.className).not.toMatch(/red|green/)
    expect(screen.queryByText(/Qəbul edilmədi/)).toBeNull()
  })

  it('from a phone whose clock ran ahead: kept, not refused', async () => {
    world.settled = [{ ...scan('ahead', '2026-12-04T05:20:00Z'), outcome: 'kept', code: 'OfflineTooOld', reason: 'ClockAhead', settledAtMs: 1 }]
    render(<OfflineScanHistory />)

    const kept = await screen.findByText('⏳ Telefonun saatı səhv idi — skan saxlanıldı, rəhbəriniz yoxlayacaq')
    expect(kept.className).not.toMatch(/red|green/)
    expect(screen.queryByText(/Qəbul edilmədi/)).toBeNull()
  })
})
