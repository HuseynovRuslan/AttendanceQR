// @vitest-environment jsdom
import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'

/**
 * «Oflayn skanlarım» says the three states a scan taken with no line can be in, and never lets one pass for another:
 * still on the phone (amber), recorded by the server (green — including a scan whose first answer was lost and whose
 * replay the server answered AlreadyRecorded), refused (red, with the reason).
 */
const world = vi.hoisted(() => ({ pending: [] as unknown[], settled: [] as unknown[] }))

vi.mock('../auth/AuthContext', () => ({ useAuth: () => ({ employeeId: 'e1' }) }))
vi.mock('../lib/offlineQueue', async (original) => ({
  ...(await original<typeof import('../lib/offlineQueue')>()),
  scansFor: async () => world.pending,
  archivedScans: async () => world.settled,
}))

import { OfflineScanHistory } from './OfflineScanHistory'

const scan = (id: string, at: string) => ({
  clientScanId: id, qrToken: 't', deviceFingerprint: 'd1', latitude: 40.4, longitude: 49.8,
  clientTimestampUtc: at, queuedAtMs: Date.parse(at), employeeId: 'e1',
})

afterEach(cleanup)

describe('the offline scan list', () => {
  it('tells waiting, recorded and refused apart', async () => {
    world.pending = [scan('waiting', '2026-12-04T05:00:00Z')]
    world.settled = [
      // AlreadyRecorded with the server's recordedAction: the lost answer, confirmed by the replay.
      { ...scan('confirmed', '2026-12-04T04:00:00Z'), outcome: 'sent', action: 'CheckIn', settledAtMs: 1 },
      // AlreadyRecorded from a server that does not say as what.
      { ...scan('confirmed-plain', '2026-12-03T14:00:00Z'), outcome: 'sent', settledAtMs: 1 },
      { ...scan('refused', '2026-12-03T04:00:00Z'), outcome: 'rejected', code: 'OutsideRadius', settledAtMs: 1 },
    ]
    render(<OfflineScanHistory />)

    const waiting = await screen.findByText('📴 Göndərilməyi gözləyir')
    const confirmed = screen.getByText('✓ Giriş kimi qeydə alındı')
    const confirmedPlain = screen.getByText('✓ Göndərildi')
    const refused = screen.getByText('✕ Qəbul edilmədi — skan iş yerindən kənarda olub')

    expect(waiting.className).toMatch(/amber/)
    expect(confirmed.className).toMatch(/green/)
    expect(confirmedPlain.className).toMatch(/green/)
    expect(refused.className).toMatch(/red/)
  })

  it('says why a scan whose id belonged to another scan was refused', async () => {
    world.pending = []
    world.settled = [{ ...scan('conflict', '2026-12-04T04:00:00Z'), outcome: 'rejected', code: 'ClientScanIdConflict', settledAtMs: 1 }]
    render(<OfflineScanHistory />)

    const refused = await screen.findByText('✕ Qəbul edilmədi — skanın identifikatoru başqa skana aiddir — yenidən skan edin')
    expect(refused.className).toMatch(/red/)
  })
})
