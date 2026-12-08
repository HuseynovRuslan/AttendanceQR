// @vitest-environment jsdom
import { act, cleanup, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * A night worker's exit kept on the phone, read by the home screen (Faza 1.1, SF-2).
 *
 * The night card was built from the profile and the history Home had just loaded. With no signal both requests throw,
 * so there was no night at all — exactly when exits are queued: a 02:00 exit read «İşdəsiniz · Giriş 02:00 · Çıxış et».
 * And after noon, with the exit still on the phone, «çıxış etməyi unutmusunuz» stood above «çıxış telefonda gözləyir».
 */
const NIGHT_WORKER = { fullName: 'Test İşçi', role: 'Employee', qrlessCheckIn: false, isFlexible: false, shiftStart: '20:00', shiftEnd: '06:00' }
const NIGHT_IN = '2026-12-04T16:00:00.000Z' // 20:00 on the 4th in Baku
const EXIT = '2026-12-04T22:00:00.000Z' // 02:00 on the 5th

const world = vi.hoisted(() => ({
  online: true,
  queue: [] as unknown[],
  records: [] as unknown[],
  today: { status: 204, data: undefined } as { status: number; data: unknown },
  profile: null as unknown,
  /** The month-to-date summary's range, as Home asked for it. */
  summary: null as [string, string] | null,
  /** /me answers 500 while everything else answers. */
  historyFails: false,
}))

const offline = async () => { throw new TypeError('Failed to fetch') }

vi.mock('../auth/AuthContext', () => ({ useAuth: () => ({ employeeId: 'e1' }) }))
vi.mock('../api/attendance', async (original) => ({
  ...(await original<typeof import('../api/attendance')>()),
  getMyProfile: async () => (world.online ? { status: 200, data: world.profile ?? NIGHT_WORKER } : offline()),
  getMyAttendance: async () => {
    if (!world.online) return offline()
    return world.historyFails ? { status: 500, data: null } : { status: 200, data: world.records }
  },
  getMySummary: async (from: string, to: string) => {
    world.summary = [from, to]
    return world.online ? { status: 200, data: { rows: [] } } : offline()
  },
  getMyToday: async () => (world.online ? world.today : offline()),
}))
vi.mock('../api/fieldVisits', () => ({ getMyFieldVisits: async () => ({ status: 200, data: [] }) }))
vi.mock('../lib/offlineQueue', async (original) => ({
  ...(await original<typeof import('../lib/offlineQueue')>()),
  scansFor: async () => world.queue,
}))
// The forgotten-check-out banner, as a marker: whether Home puts it up is what is tested, not what it fetches.
vi.mock('../components/MissedCheckoutBanner', () => ({ MissedCheckoutBanner: () => <div>ÇIXIŞ UNUDULUB</div> }))
// The rest of the screen, which this is not about.
vi.mock('../components/InstallHint', () => ({ InstallHint: () => null, installNudgeActive: () => false }))
vi.mock('../components/AnnouncementBanner', () => ({ AnnouncementBanner: () => null }))
vi.mock('../components/OfflineRejectBanner', () => ({ OfflineRejectBanner: () => null }))
vi.mock('../components/LeftScanNotice', () => ({ LeftScanNotice: () => null }))
vi.mock('../components/FieldVisitCards', () => ({ FieldVisitCards: () => null }))
vi.mock('../components/AwardCard', () => ({ AwardCard: () => null }))
vi.mock('../components/PushEnablePrompt', () => ({ PushEnablePrompt: () => null }))
vi.mock('../components/PhotoWarningGate', () => ({ PhotoWarningGate: () => null }))
vi.mock('../components/PresenceCheckCard', () => ({ PresenceCheckCard: () => null }))

import { rememberCheckOut, rememberRecords, rememberShift, rememberToday } from '../lib/todayCache'
import { HomePage } from './HomePage'

const exitQueued = () => [{
  clientScanId: 'x1', qrToken: 't', deviceFingerprint: 'd1', latitude: 40.4, longitude: 49.8,
  clientTimestampUtc: EXIT, queuedAtMs: Date.parse(EXIT), employeeId: 'e1',
}]

function renderHome() {
  return render(
    <MemoryRouter initialEntries={['/']}>
      <Routes>
        <Route path="/" element={<HomePage />} />
        <Route path="/scan" element={<div>SKAN EKRANI</div>} />
      </Routes>
    </MemoryRouter>,
  )
}

/** What the phone kept when the app was last open with a signal: the hours, and last night's open row. */
function keptFromLastTime() {
  rememberShift('e1', NIGHT_WORKER)
  rememberRecords('e1', [{ recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: NIGHT_IN, checkOutAtUtc: null } as never], 'all')
}

beforeEach(() => {
  // Only the clock is faked: the screen's own timers and the test's waits stay real.
  vi.useFakeTimers({ toFake: ['Date'] })
  Object.assign(world, { online: true, queue: [], records: [], today: { status: 204, data: undefined }, profile: null, summary: null, historyFails: false })
  sessionStorage.clear()
  localStorage.clear()
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
})

describe('no signal at 02:10, the night\'s exit taken at 02:00 kept on the phone', () => {
  beforeEach(() => {
    vi.setSystemTime(new Date('2026-12-04T22:10:00Z')) // 02:10 on the 5th in Baku
    world.online = false
    world.queue = exitQueued()
    keptFromLastTime()
  })

  it('reads as last night finished on the phone — not «İşdəsiniz · Giriş 02:00 · Çıxış et»', async () => {
    // The server said at 00:30 that today had no row of its own; the phone remembers that.
    vi.setSystemTime(new Date('2026-12-04T20:30:00Z'))
    rememberToday('e1', null)
    vi.setSystemTime(new Date('2026-12-04T22:10:00Z'))
    renderHome()

    await screen.findByText(/Gecə növbəsi · çıxış telefonda gözləyir/)
    await act(async () => { await new Promise((r) => setTimeout(r, 300)) })
    expect(screen.queryByText('İşdəsiniz')).toBeNull()
    expect(screen.queryByText('Çıxış üçün skan et')).toBeNull()
    expect(screen.queryByText('SKAN EKRANI')).toBeNull()
  })

  it('with nothing remembered about today either — the exit is still last night\'s, not a guess about today', async () => {
    renderHome()

    await screen.findByText(/Gecə növbəsi · çıxış telefonda gözləyir/)
    expect(screen.queryByText('Çıxış üçün skan et')).toBeNull()
  })

  it('with no exit taken yet, the night card says the kept hours — when the shift ends', async () => {
    world.queue = []
    renderHome()

    await screen.findByText('Çıxış üçün skan et')
    expect(screen.getByText(/20:00-də giriş etmisiniz/).textContent).toContain('Növbə bitir 06:00')
  })
})

describe('tonight after a finished morning, with no signal (08.12.2026, round 2 — the re-review)', () => {
  it('Home offers tonight\'s arrival from the early tolerance on, as the scan screen does — not a finished day', async () => {
    // The day 07:46 → 17:51, remembered as the server last said it: finished. Shift 20:00–06:00: tonight from 18:00.
    vi.setSystemTime(new Date('2026-12-05T14:30:00Z')) // 18:30
    const day = { recordId: 'd1', attendanceDate: '2026-12-05', checkInAtUtc: '2026-12-05T03:46:00.000Z', checkOutAtUtc: '2026-12-05T13:51:00.000Z' }
    rememberShift('e1', NIGHT_WORKER)
    rememberRecords('e1', [day as never], 'all')
    rememberToday('e1', day as never)
    world.online = false
    renderHome()

    expect(await screen.findByRole('button', { name: /Giriş et/ })).toBeTruthy()
  })

  it('and when the morning\'s exit is itself still in the queue', async () => {
    vi.setSystemTime(new Date('2026-12-05T14:10:00Z')) // 18:10
    const morning = { recordId: 'd1', attendanceDate: '2026-12-05', checkInAtUtc: '2026-12-05T03:46:00.000Z', checkOutAtUtc: null }
    rememberShift('e1', NIGHT_WORKER)
    rememberRecords('e1', [morning as never], 'all')
    rememberToday('e1', morning as never)
    const out = '2026-12-05T13:51:00.000Z' // 17:51
    world.queue = [{ ...exitQueued()[0] as object, clientTimestampUtc: out, queuedAtMs: Date.parse(out) }]
    world.online = false
    renderHome()

    expect(await screen.findByRole('button', { name: /Giriş et/ })).toBeTruthy()
  })

  it('and with tonight\'s arrival queued behind that exit: at work since 18:10 — «Çıxış et», not «Giriş et» (the review\'s last look, 2)', async () => {
    // Read only at the end, the day stopped at the 17:51 exit and the night rule offered «Giriş et» at 21:00: that tap went
    // out as a second arrival, and the server closed the night at 21:00 with it.
    vi.setSystemTime(new Date('2026-12-05T17:00:00Z')) // 21:00
    const morning = { recordId: 'd1', attendanceDate: '2026-12-05', checkInAtUtc: '2026-12-05T03:46:00.000Z', checkOutAtUtc: null }
    rememberShift('e1', NIGHT_WORKER)
    rememberRecords('e1', [morning as never], 'all')
    rememberToday('e1', morning as never)
    const taps = ['2026-12-05T13:51:00.000Z', '2026-12-05T14:10:00.000Z'] // 17:51 out, 18:10 tonight's arrival
    world.queue = taps.map((t, i) => ({ ...exitQueued()[0] as object, clientScanId: `q${i}`, clientTimestampUtc: t, queuedAtMs: Date.parse(t) }))
    world.online = false
    renderHome()

    expect(await screen.findByText('İşdəsiniz')).toBeTruthy()
    expect(screen.getByText(/Giriş 18:10/)).toBeTruthy()
    expect(screen.queryByRole('button', { name: /Giriş et/ })).toBeNull()
  })
})

describe('after noon, the night\'s exit (05:50) still on the phone', () => {
  it('no «çıxış etməyi unutmusunuz», and the day is open for the next arrival — the card is a button (review BLOCKER)', async () => {
    vi.setSystemTime(new Date('2026-12-05T09:00:00Z')) // 13:00 on the 5th
    const exit = '2026-12-05T01:50:00.000Z' // 05:50
    world.records = [{ recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: NIGHT_IN, checkOutAtUtc: null }]
    world.queue = [{ ...exitQueued()[0] as object, clientTimestampUtc: exit, queuedAtMs: Date.parse(exit) }]
    renderHome()

    // The exit is still said to be waiting; and a scan can be made from the card.
    await screen.findByText(/05:50.*göndərilməyi gözləyir/)
    expect(screen.getByRole('button', { name: /Giriş et/ })).toBeTruthy()
    expect(screen.queryByText('ÇIXIŞ UNUDULUB')).toBeNull()
  })

  it('the banner itself still comes for a night nobody closed — the control', async () => {
    vi.setSystemTime(new Date('2026-12-05T09:00:00Z'))
    sessionStorage.setItem('attendanceqr.autoScan', '1')
    world.records = [{ recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: NIGHT_IN, checkOutAtUtc: null }]
    renderHome()

    expect(await screen.findByText('ÇIXIŞ UNUDULUB')).toBeTruthy()
  })
})

describe("a night the phone kept, and the server's «nothing today» (review SHOULD-FIX A)", () => {
  // «Elastik», in at 18:00. The 02:00 exit was saved offline and the background drain has since sent it — which the rows
  // kept on the phone never heard of. The server's 204 now means: no row today, and no night to carry over.
  const FLEX = { ...NIGHT_WORKER, isFlexible: true, shiftStart: null, shiftEnd: null }
  beforeEach(() => {
    vi.setSystemTime(new Date('2026-12-05T05:00:00Z')) // 09:00
    world.profile = FLEX
    rememberShift('e1', FLEX)
    rememberRecords('e1', [{ recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: '2026-12-04T14:00:00.000Z', checkOutAtUtc: null } as never], 'all')
    sessionStorage.setItem('attendanceqr.autoScan', '1')
  })

  it('online, the history request failing, /me/today answering 204: no night card made of the kept rows', async () => {
    world.historyFails = true
    renderHome()

    await screen.findByText('Hələ giriş etməmisiniz')
    expect(screen.queryByText(/Gecə növbəsi/)).toBeNull()
  })

  it('offline, the server having said «nothing today» at 08:00: no night card made of the kept rows', async () => {
    vi.setSystemTime(new Date('2026-12-05T04:00:00Z')) // 08:00
    rememberToday('e1', null)
    vi.setSystemTime(new Date('2026-12-05T05:00:00Z')) // 09:00
    world.online = false
    renderHome()

    await screen.findByText('Hələ giriş etməmisiniz')
    expect(screen.queryByText(/Gecə növbəsi/)).toBeNull()
  })

  it('offline with nothing remembered of today: the kept night is the best word there is — the control', async () => {
    world.online = false
    renderHome()

    expect(await screen.findByText(/Gecə növbəsi/)).toBeTruthy()
  })
})

describe('the remembered /me/today answer, once its night is closed (re-review, SF-A)', () => {
  it('«Elastik»: carried over at 05:00, closed by the drain at 06:30 — at 09:00 with no signal, no night card', async () => {
    const FLEX = { ...NIGHT_WORKER, isFlexible: true, shiftStart: null, shiftEnd: null }
    const IN_22 = '2026-12-04T18:00:00.000Z'
    const carried = { recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: IN_22, checkOutAtUtc: null, carriedOver: true }
    vi.setSystemTime(new Date('2026-12-05T01:00:00Z')) // 05:00: the server's answer, remembered
    rememberShift('e1', FLEX)
    rememberToday('e1', carried as never)
    rememberRecords('e1', [carried as never], 'merge')
    vi.setSystemTime(new Date('2026-12-05T02:30:00Z')) // 06:30: the drain delivers the 06:00 exit (lib/offlineSync)
    rememberCheckOut('e1', { recordId: 'r1', checkInAtUtc: IN_22, checkOutAtUtc: '2026-12-05T02:00:00.000Z' })
    vi.setSystemTime(new Date('2026-12-05T05:00:00Z')) // 09:00
    world.online = false
    sessionStorage.setItem('attendanceqr.autoScan', '1')
    renderHome()

    await screen.findByText('Hələ giriş etməmisiniz')
    expect(screen.queryByText(/Gecə növbəsi/)).toBeNull()
  })
})

describe('an exit still on the phone does not end the next arrival (review BLOCKER)', () => {
  it("21:00, no signal, the 02:00 exit still waiting: tonight's arrival can be made from the card", async () => {
    vi.setSystemTime(new Date('2026-12-05T17:00:00Z')) // 21:00 on the 5th
    world.online = false
    world.queue = exitQueued() // 02:00 on the 5th
    keptFromLastTime()
    renderHome()

    const card = await screen.findByRole('button', { name: /Skan et|Giriş et/ })
    expect(card.textContent).toMatch(/02:00.*göndərilməyi gözləyir/)
    expect(screen.queryByText(/Gecə növbəsi · çıxış telefonda gözləyir/)).toBeNull()
  })

  it('«Elastik»: in at 09:00 and out at 12:00 on the phone — the card offers the next session', async () => {
    vi.setSystemTime(new Date('2026-12-05T09:00:00Z')) // 13:00
    world.profile = { ...NIGHT_WORKER, isFlexible: true, shiftStart: null, shiftEnd: null }
    const tapAt = (iso: string) => ({ ...exitQueued()[0] as object, clientScanId: iso, clientTimestampUtc: iso, queuedAtMs: Date.parse(iso) })
    world.queue = [tapAt('2026-12-05T05:00:00.000Z'), tapAt('2026-12-05T08:00:00.000Z')]
    sessionStorage.setItem('attendanceqr.autoScan', '1')
    renderHome()

    const card = await screen.findByRole('button', { name: /Giriş et/ })
    expect(card.textContent).toContain('Yenidən işə başlayırsınızsa, giriş edin')
    expect(card.textContent).toMatch(/12:00.*göndərilməyi gözləyir/)
  })
})

describe("last night's arrival still on the phone after midnight (SF-3)", () => {
  // Shift 22:00–06:00. The 22:00 arrival was taken with no signal; the app is opened online at 02:30, before the drain
  // has sent it. The server knows no night.
  const ARRIVAL = '2026-12-04T18:00:00.000Z' // 22:00 on the 4th
  beforeEach(() => {
    vi.setSystemTime(new Date('2026-12-04T22:30:00Z')) // 02:30 on the 5th
    world.profile = { ...NIGHT_WORKER, shiftStart: '22:00', shiftEnd: '06:00' }
    world.queue = [{
      clientScanId: 'a1', qrToken: 't', deviceFingerprint: 'd1', latitude: 40.4, longitude: 49.8,
      clientTimestampUtc: ARRIVAL, queuedAtMs: Date.parse(ARRIVAL), employeeId: 'e1',
    }]
  })

  it('is last night\'s shift on the card, waiting to be sent — not «Hələ giriş etməmisiniz», and no scanner opened', async () => {
    renderHome()

    await screen.findByText(/Gecə növbəsi/)
    expect(screen.getByText('📴 Göndərilməyi gözləyir')).toBeTruthy()
    expect(screen.getByText(/22:00-də giriş etmisiniz/)).toBeTruthy()
    await act(async () => { await new Promise((r) => setTimeout(r, 300)) })
    expect(screen.queryByText('Hələ giriş etməmisiniz')).toBeNull()
    expect(screen.queryByText('SKAN EKRANI')).toBeNull()
  })

  it('the scanner is not opened by itself while any scan waits on the phone — whatever the card makes of it', async () => {
    // A day worker at 08:10, yesterday's exit still queued: the card is «Giriş et», as it was. The jump is not.
    vi.setSystemTime(new Date('2026-12-05T04:10:00Z'))
    world.profile = { ...NIGHT_WORKER, shiftStart: '09:00', shiftEnd: '18:00' }
    world.queue = [{ ...(world.queue[0] as object), clientTimestampUtc: '2026-12-04T14:00:00.000Z' }]
    renderHome()

    await screen.findByText('Hələ giriş etməmisiniz')
    await act(async () => { await new Promise((r) => setTimeout(r, 300)) })
    expect(screen.queryByText('SKAN EKRANI')).toBeNull()
  })

  it('with nothing waiting, the scanner still opens by itself — the control', async () => {
    vi.setSystemTime(new Date('2026-12-05T04:10:00Z'))
    world.profile = { ...NIGHT_WORKER, shiftStart: '09:00', shiftEnd: '18:00' }
    world.queue = []
    renderHome()

    expect(await screen.findByText('SKAN EKRANI')).toBeTruthy()
  })
})

describe("the month-to-date figures (Faza 1.1, review NIT)", () => {
  it("ask for the company's month — not the phone's, at 01:00 on the 1st on a phone set to UTC", async () => {
    const bakuTz = process.env.TZ
    process.env.TZ = 'UTC'
    try {
      vi.setSystemTime(new Date('2026-11-30T21:00:00Z')) // 01:00 on 1 December in Baku
      sessionStorage.setItem('attendanceqr.autoScan', '1')
      renderHome()

      await waitFor(() => expect(world.summary).toEqual(['2026-12-01', '2026-12-01']))
    } finally {
      process.env.TZ = bakuTz
    }
  })
})

describe('/me/today carries last night over (N2)', () => {
  it('a night covered by a day worker is shown as the night it is — only the server knew it was one', async () => {
    // Own hours 09:00–18:00, a night covered 22:00–06:00: the profile cannot say «night», the server's answer does.
    vi.setSystemTime(new Date('2026-12-05T02:00:00Z')) // 06:00 on the 5th
    const coverIn = '2026-12-04T18:00:00.000Z'
    world.profile = { ...NIGHT_WORKER, shiftStart: '09:00', shiftEnd: '18:00' }
    world.records = [{ recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: coverIn, checkOutAtUtc: null }]
    world.today = { status: 200, data: { recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: coverIn, checkOutAtUtc: null, carriedOver: true } }
    sessionStorage.setItem('attendanceqr.autoScan', '1')
    renderHome()

    await screen.findByText(/Gecə növbəsi/)
    expect(screen.getByText('Çıxış üçün skan et')).toBeTruthy()
    expect(screen.queryByText('Hələ giriş etməmisiniz')).toBeNull()
  })
})
