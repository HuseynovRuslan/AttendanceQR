import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * An account switch on a crew phone while the person leaving still has a scan on its way. The switch waits for the
 * scan (it lives only in memory until answered or kept): the new token goes in and the app reloads only then, into the
 * account picked last. The page is a stand-in: an event target with a clock and a recorded navigation.
 */
import { holdReloads } from './chunkLoad'
import { finishSwitch, switchPending, watchAccountChanges } from './switchReload'

/** What happened, in order: «token X» when a switch put its token in, the address when the app reloaded. */
let log: string[] = []
const pick = (who: string, to: string) => finishSwitch(to, () => log.push(`token ${who}`))

beforeEach(() => {
  vi.useFakeTimers()
  log = []
  const page = Object.assign(new EventTarget(), {
    setTimeout: (fn: () => void, ms: number) => setTimeout(fn, ms),
    clearTimeout: (id: ReturnType<typeof setTimeout>) => clearTimeout(id),
    location: { assign: (to: string) => log.push(to), replace: (to: string) => log.push(`replace ${to}`) },
  })
  vi.stubGlobal('window', page)
})
afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

describe('a change in another tab', () => {
  it('waits for every send, rechecks the latest account and replaces the screen only once', () => {
    let target = '/home'
    const stop = watchAccountChanges(() => target)
    const scanDone = holdReloads()
    const visitDone = holdReloads()
    window.dispatchEvent(new Event('storage'))
    vi.advanceTimersByTime(65_000)
    scanDone()
    expect(log).toEqual([])
    target = '/login'
    visitDone()
    window.dispatchEvent(new Event('pageshow'))
    expect(log).toEqual(['replace /login'])
    stop()
  })

  it('does not reload when the same account is active again or the screen has unmounted', () => {
    let target: string | null = '/home'
    const stop = watchAccountChanges(() => target)
    const done = holdReloads()
    window.dispatchEvent(new Event('storage'))
    target = null
    done()
    window.dispatchEvent(new Event('pageshow'))
    stop()
    target = '/home'
    window.dispatchEvent(new Event('storage'))
    expect(log).toEqual([])
  })
})

describe('the end of an account switch', () => {
  it('with no scan under way: the token, then the reload, at once — and nothing to wait for', () => {
    expect(pick('B', '/home')).toBe(false)
    expect(log).toEqual(['token B', '/home'])
  })

  it('with a scan under way: nothing changes — not even the token — until the scan has ended', () => {
    const release = holdReloads()
    expect(pick('B', '/home')).toBe(true)
    // Waiting: nothing new may start meanwhile (ScanPage, SiteVisitPage ask this).
    expect(switchPending()).toBe(true)
    vi.advanceTimersByTime(10_000)
    expect(log).toEqual([])

    release()
    expect(log).toEqual(['token B', '/home'])
    expect(switchPending()).toBe(false)
  })

  it('the page goes away while it waits (pulled to refresh, the app closed): the pick is kept — its token goes in', () => {
    const release = holdReloads()
    pick('B', '/home')
    window.dispatchEvent(new Event('pagehide'))
    expect(log).toEqual(['token B'])

    // Had the page stayed after all, the switch still ends once — with no second token.
    release()
    expect(log).toEqual(['token B', '/home'])
  })

  it('two picks while waiting: one token, one reload, both of the account picked last', () => {
    const release = holdReloads()
    pick('B', '/home')
    pick('C', '/admin')
    release()
    expect(log).toEqual(['token C', '/admin'])
  })

  it('a scan that never ends holds it one minute at most', () => {
    const release = holdReloads()
    pick('B', '/home')
    vi.advanceTimersByTime(59_999)
    expect(log).toEqual([])
    vi.advanceTimersByTime(1)
    expect(log).toEqual(['token B', '/home'])
    // Its late end does not switch or reload a second time.
    release()
    expect(log).toEqual(['token B', '/home'])
  })
})
