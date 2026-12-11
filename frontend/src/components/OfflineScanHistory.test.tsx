// @vitest-environment jsdom
import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'

/**
 * «Oflayn skanlarım» says the three states a scan taken with no line can be in, and never lets one pass for another:
 * still on the phone (amber), recorded by the server (green — including a scan whose first answer was lost and whose
 * replay the server answered AlreadyRecorded), refused (red, with the reason).
 */
const world = vi.hoisted(() => ({
  pending: [] as unknown[],
  settled: [] as unknown[],
  orphans: { waiting: [] as unknown[], lost: [] as unknown[] },
}))

vi.mock('../auth/AuthContext', () => ({ useAuth: () => ({ employeeId: 'e1' }) }))
vi.mock('../lib/offlineQueue', async (original) => ({
  ...(await original<typeof import('../lib/offlineQueue')>()),
  scansFor: async () => world.pending,
  archivedScans: async () => world.settled,
  orphanedScans: async () => world.orphans,
}))

import { OfflineScanHistory } from './OfflineScanHistory'
import { REJECT_CODE_TEXT } from '../lib/offlineRejects'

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

    // Not «yenidən skan edin» (Faza 1.1): the replay was refused hours after the tap, and a scan made now is at the wrong
    // time — as a check-in or a check-out of a day that has moved on.
    const refused = await screen.findByText('✕ Qəbul edilmədi — skanın identifikatoru başqa skana aid çıxdı')
    expect(refused.className).toMatch(/red/)
  })

  it('no reason a replay was refused for asks for a scan now (Faza 1.1)', () => {
    for (const reason of Object.values(REJECT_CODE_TEXT)) expect(reason).not.toMatch(/skan edin/i)
  })

  it('a scan the server kept for a person reads as kept — neither recorded nor refused (08.12.2026)', async () => {
    world.pending = []
    world.settled = [{ ...scan('kept', '2026-12-04T15:00:00Z'), outcome: 'kept', code: 'AlreadyCompleted', reason: 'AfterDayClosed', settledAtMs: 1 }]
    world.orphans = { waiting: [], lost: [] }
    render(<OfflineScanHistory />)

    const kept = await screen.findByText('⏳ Saxlanıldı — rəhbəriniz yoxlayıb qeyd edəcək')
    expect(kept.className).not.toMatch(/red|green/)
  })
})

describe('scans of accounts no longer on this phone (08.12.2026 — never lost in silence)', () => {
  it('are shown to whoever holds the phone, with counts and times and what sends them', async () => {
    world.pending = []
    world.settled = []
    world.orphans = {
      waiting: [{ ...scan('o1', '2026-12-03T04:00:00Z'), employeeId: 'gone' }, { ...scan('o2', '2026-12-04T04:00:00Z'), employeeId: 'gone' }],
      lost: [{ ...scan('o3', '2026-11-05T04:00:00Z'), employeeId: 'gone', outcome: 'expired', settledAtMs: Date.now() }],
    }
    render(<OfflineScanHistory />)

    expect(await screen.findByText('⚠️ Bu telefonda başqa hesabların skanları var')).toBeTruthy()
    expect(screen.getByText(/2 skan göndərilməyi gözləyir/)).toBeTruthy()
    expect(screen.getByText(/yenidən daxil olanda göndəriləcək/)).toBeTruthy()
    expect(screen.getByText(/1 skan vaxtında göndərilə bilmədi/)).toBeTruthy()
    // The person's own list stays out of it: they have none.
    expect(screen.queryByText('📴 Oflayn skanlarım')).toBeNull()
  })

  it('say nothing when there are none', async () => {
    world.pending = []
    world.settled = []
    world.orphans = { waiting: [], lost: [] }
    const { container } = render(<OfflineScanHistory />)
    await new Promise((r) => setTimeout(r, 0))
    expect(container.textContent).toBe('')
  })
})
