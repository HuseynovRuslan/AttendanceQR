import { describe, expect, it } from 'vitest'
import type { AttendanceRecord } from '../api/attendance'
import { flexibleSessionState, nightShiftState, withPendingScans, type TodayState } from './att'

/**
 * The home screen after a scan taken with no signal.
 *
 * Reported from the field: the card still read "Giriş et · Hələ giriş etməmisiniz" after an offline
 * check-in, because it was built only from what the SERVER knows. People concluded the scan had
 * failed and scanned again — and that second tap is a separate scan with its own id, so once the two
 * are far enough apart the second is not a duplicate, it is a CHECK-OUT. A day that opened at 08:50
 * and was scanned again at 09:05 closes at nine in the morning.
 *
 * So these tests are mostly about the two directions of being wrong. Claiming too little makes people
 * scan again, which is the bug. Claiming too much — saying a day is finished when the server may yet
 * decline the second tap — tells someone they can go home. The rule below only ever moves the day
 * forward one step.
 */

const TODAY = '2026-08-31'
const at = (t: string) => ({ clientTimestampUtc: `${TODAY}T${t}:00.000Z` })

describe('a queued scan counts on the employee\'s own screen', () => {
  it('turns "not checked in" into "at work"', () => {
    const out = withPendingScans({ kind: 'none' }, [at('08:50')], TODAY)

    expect(out).toEqual({ kind: 'in', checkIn: `${TODAY}T08:50:00.000Z`, pending: true })
  })

  it('marks it as still waiting to be sent', () => {
    // The screen has to be honest that the server has not confirmed it — the alternative is a card
    // that looks identical to a synced day and quietly disagrees with the admin's board.
    const out = withPendingScans({ kind: 'none' }, [at('08:50')], TODAY)

    expect(out.kind === 'in' && out.pending).toBe(true)
  })

  it('closes the day when the check-out is the queued one', () => {
    // The other half: the check-in synced, the way out did not. Left alone the card says "Çıxış et"
    // and invites a third scan.
    const server: TodayState = { kind: 'in', checkIn: `${TODAY}T08:50:00.000Z` }

    const out = withPendingScans(server, [at('18:05')], TODAY)

    expect(out).toEqual({
      kind: 'done', checkIn: `${TODAY}T08:50:00.000Z`, checkOut: `${TODAY}T18:05:00.000Z`, pending: true,
    })
  })
})

describe('a check-in AND a check-out both waiting on the phone', () => {
  // Staging, 2026-09-18: in at 14:25 and out at 14:35, both with no signal — and the card still said
  // «İşdəsiniz · Çıxış et». Whoever had just checked out was asked to do it again. The phone knows the
  // server's rules, so it can say what the server will do.

  it('a confirmed early exit closes the day on the screen', () => {
    const out = withPendingScans(
      { kind: 'none' },
      [at('14:25'), { ...at('14:35'), confirmEarlyCheckOut: true }],
      TODAY)

    expect(out).toEqual({
      kind: 'done', checkIn: `${TODAY}T14:25:00.000Z`, checkOut: `${TODAY}T14:35:00.000Z`, pending: true,
    })
  })

  it('an exit hours later needs no «bəli» to count', () => {
    const out = withPendingScans({ kind: 'none' }, [at('08:50'), at('18:05')], TODAY)

    expect(out.kind).toBe('done')
  })

  it("an unconfirmed early tap after the server's check-in is ignored, as the server ignores it", () => {
    const server: TodayState = { kind: 'in', checkIn: `${TODAY}T08:50:00.000Z` }

    expect(withPendingScans(server, [at('09:05')], TODAY)).toEqual(server)
  })
})

describe('what it refuses to conclude', () => {
  it('a nervous second tap nobody confirmed stays "at work"', () => {
    // Fifteen minutes after arriving, with no «bəli, çıxıram»: the server keeps the check-in and
    // ignores the tap (EarlyCheckOutRules), so the screen must not announce a check-out either.
    const out = withPendingScans({ kind: 'none' }, [at('08:50'), at('09:05')], TODAY)

    expect(out.kind).toBe('in')
  })

  it('a tap inside the double-tap window is no way out, even confirmed', () => {
    const out = withPendingScans({ kind: 'none' }, [at('08:50'), { ...at('08:52'), confirmEarlyCheckOut: true }], TODAY)

    expect(out.kind).toBe('in')
  })

  it('leaves a finished day alone', () => {
    const done: TodayState = {
      kind: 'done', checkIn: `${TODAY}T08:50:00.000Z`, checkOut: `${TODAY}T18:00:00.000Z`,
    }

    expect(withPendingScans(done, [at('18:30')], TODAY)).toEqual(done)
  })

  it('ignores a queued tap from before the server\'s check-in', () => {
    // The check-in reached the server some other way — a replay from another tab, a second phone —
    // and the queued copy is now just a leftover. It is not a way out.
    const server: TodayState = { kind: 'in', checkIn: `${TODAY}T08:50:00.000Z` }

    expect(withPendingScans(server, [at('08:49')], TODAY)).toEqual(server)
  })

  it('ignores yesterday\'s leftovers', () => {
    // The queue holds scans for up to 18 hours, so an overnight shift's tap is still in there in the
    // morning. It is not today's check-in.
    // 22:10 yesterday evening in Baku. (This read 22:10Z, which is 02:10 TODAY in Baku — it passed only because the
    // view compared UTC dates, the very bug of audit P1-C.)
    const stale = { clientTimestampUtc: '2026-08-30T18:10:00.000Z' }

    expect(withPendingScans({ kind: 'none' }, [stale], TODAY)).toEqual({ kind: 'none' })
  })

  it('changes nothing when the queue is empty', () => {
    expect(withPendingScans({ kind: 'none' }, [], TODAY)).toEqual({ kind: 'none' })
  })
})

describe("a tap's day is the company's, not UTC's (audit P1-C)", () => {
  // Baku is UTC+4. From 00:00 to 04:00 a tap's UTC date is still the day before, and the view compared that date with
  // the company's: a night worker's offline arrival dropped out of it, the card said «Hələ giriş etməmisiniz», and the
  // second scan it invited is the one the server later reads as a check-out.
  const DAY = '2026-12-04'
  const tap = (iso: string) => ({ clientTimestampUtc: iso })

  it.each([
    ['00:30', '2026-12-03T20:30:00.000Z'],
    ['03:59', '2026-12-03T23:59:00.000Z'],
    ['04:00', '2026-12-04T00:00:00.000Z'],
  ])("a tap at %s in Baku is that day's arrival", (_baku, iso) => {
    expect(withPendingScans({ kind: 'none' }, [tap(iso)], DAY)).toEqual({ kind: 'in', checkIn: iso, pending: true })
  })

  it("a night shift begun at 23:30 belongs to that evening — after midnight the new day has no arrival of its own", () => {
    const evening = '2026-12-03T19:30:00.000Z' // 23:30 on the 3rd in Baku

    expect(withPendingScans({ kind: 'none' }, [tap(evening)], '2026-12-03'))
      .toEqual({ kind: 'in', checkIn: evening, pending: true })
    expect(withPendingScans({ kind: 'none' }, [tap(evening)], DAY)).toEqual({ kind: 'none' })
  })

  it('a night shift begun after midnight: in at 00:20, out at 08:30 — one day, finished on the phone', () => {
    // UTC puts the arrival on the 3rd and the exit on the 4th: the view used to drop the arrival and read the exit as
    // a fresh check-in at 08:30 — «Çıxış et» to somebody who had just left.
    const arrival = '2026-12-03T20:20:00.000Z'
    const exit = '2026-12-04T04:30:00.000Z'

    expect(withPendingScans({ kind: 'none' }, [tap(arrival), tap(exit)], DAY))
      .toEqual({ kind: 'done', checkIn: arrival, checkOut: exit, pending: true })
  })

  it('a time that cannot be read is no day\'s tap — and does not break the screen', () => {
    expect(withPendingScans({ kind: 'none' }, [tap('not a time')], DAY)).toEqual({ kind: 'none' })
  })
})

describe("a night worker's offline exit closes last night, not today (Faza 1, P1-C)", () => {
  // In at 20:00 on the 3rd (Baku), the shift ends at 06:00. Before noon the server files a scan as the check-out of that
  // open night — judged at the moment the scan was taken. Read against today alone, the 02:00 exit became
  // «İşdəsiniz · Giriş 02:00» with «Çıxış et» under it, and that second tap is one the server books as a new arrival.
  const DAY = '2026-12-04'
  const IN = '2026-12-03T16:00:00.000Z' // 20:00 on the 3rd in Baku
  const tap = (iso: string) => ({ clientTimestampUtc: iso })
  const rec = (p: Partial<AttendanceRecord>): AttendanceRecord =>
    ({ attendanceDate: '2026-12-03', checkInAtUtc: null, checkOutAtUtc: null, ...p }) as AttendanceRecord
  const openNight = [rec({ checkInAtUtc: IN })]
  const nightWorker = (records: AttendanceRecord[]) => (at: Date) => nightShiftState(records, '20:00', '06:00', at)

  it('a 02:00 exit on the phone reads as the night finished, waiting to be sent', () => {
    const exit = '2026-12-03T22:00:00.000Z' // 02:00 on the 4th

    expect(withPendingScans({ kind: 'none' }, [tap(exit)], DAY, { nightAt: nightWorker(openNight) }))
      .toEqual({ kind: 'done', checkIn: IN, checkOut: exit, pending: true, night: true })
  })

  it('still the night\'s exit when the phone is read after noon — the server judges the tap by when it was taken', () => {
    // Offline from 05:50 until the afternoon: at 13:00 nightShiftState(now) is null, but the tap was taken at 05:50.
    const exit = '2026-12-04T01:50:00.000Z' // 05:50 on the 4th

    expect(withPendingScans({ kind: 'none' }, [tap(exit)], DAY, { nightAt: nightWorker(openNight) }))
      .toEqual({ kind: 'done', checkIn: IN, checkOut: exit, pending: true, night: true })
  })

  it('a tap after noon is today\'s arrival — the server has stopped closing last night by then', () => {
    const afternoon = '2026-12-04T09:00:00.000Z' // 13:00 on the 4th

    expect(withPendingScans({ kind: 'none' }, [tap(afternoon)], DAY, { nightAt: nightWorker(openNight) }))
      .toEqual({ kind: 'in', checkIn: afternoon, pending: true })
  })

  it('a day worker with the same open record gets no night: the tap is today\'s arrival, as before', () => {
    const exit = '2026-12-03T22:00:00.000Z'
    const dayWorker = (at: Date) => nightShiftState(openNight, '09:00', '18:00', at)

    expect(withPendingScans({ kind: 'none' }, [tap(exit)], DAY, { nightAt: dayWorker }))
      .toEqual({ kind: 'in', checkIn: exit, pending: true })
  })

  it('«Elastik qrafik»: last night\'s session closed by the queued tap, within its 16 hours', () => {
    const exit = '2026-12-03T22:00:00.000Z'
    const flexible = (at: Date) => flexibleSessionState(openNight, at)

    expect(withPendingScans({ kind: 'none' }, [tap(exit)], DAY, { nightAt: flexible }))
      .toEqual({ kind: 'done', checkIn: IN, checkOut: exit, pending: true, night: true })
  })

  it('a night already closed on the server leaves the tap to today', () => {
    const closed = [rec({ checkInAtUtc: IN, checkOutAtUtc: '2026-12-03T22:00:00.000Z' })]
    const again = '2026-12-04T02:30:00.000Z' // 06:30

    expect(withPendingScans({ kind: 'none' }, [tap(again)], DAY, { nightAt: nightWorker(closed) }))
      .toEqual({ kind: 'in', checkIn: again, pending: true })
  })

  it('a day that already has its own row is not touched by the night', () => {
    const server: TodayState = { kind: 'in', checkIn: '2026-12-04T04:00:00.000Z' }

    expect(withPendingScans(server, [tap('2026-12-04T13:00:00.000Z')], DAY, { nightAt: nightWorker(openNight) }))
      .toEqual({ kind: 'done', checkIn: '2026-12-04T04:00:00.000Z', checkOut: '2026-12-04T13:00:00.000Z', pending: true })
  })
})
