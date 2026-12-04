// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * The phone's half of «Production-da ölçmə yoxdur» (audit 03.12.2026, P1-5): the server's own time read off its
 * Server-Timing header, the app's errors reported once each and never the network's, and the Android app asked
 * whether a mock-location app supplies the position (P1-6) — never a browser.
 */
const apiRequest = vi.fn(async (..._args: unknown[]) => ({ status: 202, data: null }))
let token: string | null = 'jwt'
let native = false
let pluginAnswer: () => Promise<{ mock: boolean | null }> = async () => ({ mock: false })

vi.mock('../api/client', async (original) => ({
  ...(await original<typeof import('../api/client')>()),
  apiRequest: (...a: unknown[]) => apiRequest(...a),
  getToken: () => token,
}))
vi.mock('./host', async (original) => ({
  ...(await original<typeof import('./host')>()),
  isNativeApp: () => native,
}))
vi.mock('@capacitor/core', async (original) => ({
  ...(await original<typeof import('@capacitor/core')>()),
  registerPlugin: () => ({ check: () => pluginAnswer() }),
}))

import { serverTimingMs } from '../api/client'
import { reportClientError, resetClientErrorReports } from './clientErrors'
import { mockLocationNow } from './mockLocation'

const flush = () => new Promise((r) => setTimeout(r, 0))
const errorBodies = () => apiRequest.mock.calls
  .filter((c) => c[0] === '/api/telemetry/error')
  .map((c) => (c[1] as { body: { message: string; path: string } }).body)

beforeEach(() => {
  apiRequest.mockClear()
  resetClientErrorReports()
  token = 'jwt'
  native = false
  pluginAnswer = async () => ({ mock: false })
})
afterEach(() => vi.useRealTimers())

describe('the server’s own time, from its Server-Timing header', () => {
  it('reads «app;dur=…» wherever it stands, and nothing else', () => {
    expect(serverTimingMs('app;dur=41.7')).toBe(41.7)
    expect(serverTimingMs('cdn;desc=hit, app;dur=5')).toBe(5)
    expect(serverTimingMs('app;desc="api";dur=12.5')).toBe(12.5)
    expect(serverTimingMs('db;dur=3')).toBeUndefined()
    expect(serverTimingMs(null)).toBeUndefined()
    expect(serverTimingMs(undefined)).toBeUndefined()
  })
})

describe('an error the app ran into', () => {
  it('is sent once, with the screen but not its query string', async () => {
    window.history.pushState({}, '', '/scan?timing=1')
    reportClientError(new TypeError('x is undefined'))
    reportClientError(new TypeError('x is undefined'))
    await flush()

    expect(errorBodies()).toHaveLength(1)
    expect(errorBodies()[0]).toMatchObject({ message: 'TypeError: x is undefined', path: '/scan' })
  })

  it('is not the network failing, nor a request we cancelled', async () => {
    reportClientError(new TypeError('Failed to fetch'))
    reportClientError(new DOMException('The operation was aborted', 'AbortError'))
    reportClientError('Script error.')
    await flush()

    expect(errorBodies()).toHaveLength(0)
  })

  it('is not sent with nobody signed in — the call would bounce the screen to the login', async () => {
    token = null
    reportClientError(new Error('boom'))
    await flush()

    expect(errorBodies()).toHaveLength(0)
  })

  it('stops after a few in one page load', async () => {
    for (let i = 0; i < 12; i++) reportClientError(new Error(`boom ${i}`))
    await flush()

    expect(errorBodies()).toHaveLength(5)
  })
})

describe('is a mock-location app supplying the position?', () => {
  it('is never asked in a browser', async () => {
    expect(await mockLocationNow()).toBeNull()
  })

  it('is the Android app’s answer when it has one', async () => {
    native = true
    pluginAnswer = async () => ({ mock: true })
    expect(await mockLocationNow()).toBe(true)
  })

  it('is «unknown» from an app built before the plugin existed', async () => {
    native = true
    pluginAnswer = async () => { throw new Error('"MockLocation" plugin is not implemented on android') }
    expect(await mockLocationNow()).toBeNull()
  })

  it('is «unknown» rather than a wait when the phone is slow to say', async () => {
    vi.useFakeTimers()
    native = true
    pluginAnswer = () => new Promise(() => {})
    const answer = mockLocationNow()
    await vi.advanceTimersByTimeAsync(400)
    expect(await answer).toBeNull()
  })
})
