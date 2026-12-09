// @vitest-environment jsdom
import { act, cleanup, render, screen } from '@testing-library/react'
import { Component, Suspense, type ReactNode } from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  holdReloads, importWithRetry, isChunkLoadError, lazyRoute, reloadOnceForChunks, setReloadForTests, startChunkRecovery,
} from './chunkLoad'

/**
 * Dynamic imports on a weak line and after a deploy (Faza 1.1, N3): «TypeError: Importing a module script failed» on
 * iPhones — on /scan as an unhandled rejection, on /field as the error screen. A file is asked for again twice; one
 * that still will not load reloads the page once per build and tab, and never during a scan.
 */
const safari = () => new TypeError('Importing a module script failed.')
const chrome = () => new TypeError('Failed to fetch dynamically imported module: https://app/assets/FieldVisitsPage-x.js')

let reloads = 0
beforeEach(() => {
  vi.useFakeTimers()
  reloads = 0
  setReloadForTests(() => { reloads++ })
  sessionStorage.clear()
})
afterEach(() => {
  cleanup()
  setReloadForTests(null)
  vi.useRealTimers()
})

describe('what counts as a file that did not load', () => {
  it('each engine\'s words for it — and not an error thrown by the code inside', () => {
    expect(isChunkLoadError(safari())).toBe(true)
    expect(isChunkLoadError(chrome())).toBe(true)
    expect(isChunkLoadError(new TypeError('error loading dynamically imported module: x.js'))).toBe(true)
    expect(isChunkLoadError(new Error('Unable to preload CSS for /assets/hq-x.css'))).toBe(true)
    expect(isChunkLoadError(new TypeError("Cannot read properties of undefined (reading 'x')"))).toBe(false)
  })
})

describe('a file asked for again', () => {
  it('loads on the third try after two failures, a short pause before each', async () => {
    let calls = 0
    const load = importWithRetry(async () => {
      calls++
      if (calls < 3) throw safari()
      return 'module'
    })
    await vi.advanceTimersByTimeAsync(399)
    expect(calls).toBe(1)
    await vi.advanceTimersByTimeAsync(1)
    expect(calls).toBe(2)
    await vi.advanceTimersByTimeAsync(1500)
    await expect(load).resolves.toBe('module')
    expect(calls).toBe(3)
  })

  it('gives up after two retries', async () => {
    let calls = 0
    const load = importWithRetry(async () => { calls++; throw chrome() })
    const settled = load.catch((e: unknown) => e)
    await vi.advanceTimersByTimeAsync(2000)
    expect(await settled).toBeInstanceOf(TypeError)
    expect(calls).toBe(3)
  })

  it('an error inside the module is not a network blip: thrown at once', async () => {
    let calls = 0
    await expect(importWithRetry(async () => { calls++; throw new SyntaxError('Unexpected token') })).rejects.toThrow('Unexpected token')
    expect(calls).toBe(1)
  })
})

describe('the one reload', () => {
  it('happens once per build and tab, so a reload that lands on the same copy cannot spin', () => {
    expect(reloadOnceForChunks()).toBe(true)
    expect(reloadOnceForChunks()).toBe(false)
    expect(reloads).toBe(1)
  })

  it('never during a scan — its selfie and position are only in memory; after it, yes', () => {
    const release = holdReloads()
    expect(reloadOnceForChunks()).toBe(false)
    release()
    release() // twice is once
    expect(reloadOnceForChunks()).toBe(true)
    expect(reloads).toBe(1)
  })

  it('not with no connection — a reload then fetches nothing newer, and outside the service worker it is an error page', () => {
    const offline = vi.spyOn(navigator, 'onLine', 'get').mockReturnValue(false)
    expect(reloadOnceForChunks()).toBe(false)
    expect(reloads).toBe(0)
    offline.mockRestore()
    // The line back, the one reload is still there to be had.
    expect(reloadOnceForChunks()).toBe(true)
  })

  it('not at all where the guard cannot be kept — a private window must not reload in a loop', () => {
    const broken = { getItem: () => { throw new Error('denied') }, setItem: () => {} } as unknown as Storage
    expect(reloadOnceForChunks(broken)).toBe(false)
    expect(reloads).toBe(0)
  })
})

class Boundary extends Component<{ children: ReactNode }, { failed: boolean }> {
  state = { failed: false }
  static getDerivedStateFromError() { return { failed: true } }
  render() { return this.state.failed ? <div>XƏTA EKRANI</div> : this.props.children }
}

function showRoute(load: () => Promise<{ default: () => JSX.Element }>) {
  const Route = lazyRoute(load)
  render(<Boundary><Suspense fallback={<div>GÖZLƏYİR</div>}><Route /></Suspense></Boundary>)
}

const Field = () => <div>SAHƏ EKRANI</div>

describe('a lazy route', () => {
  it('whose file loads on a retry is shown — no reload, no error screen', async () => {
    let calls = 0
    showRoute(async () => { if (++calls < 2) throw safari(); return { default: Field } })
    await act(async () => { await vi.advanceTimersByTimeAsync(500) })

    expect(screen.getByText('SAHƏ EKRANI')).toBeTruthy()
    expect(reloads).toBe(0)
  })

  it('whose file never loads reloads the page once — and does not show the error screen meanwhile', async () => {
    showRoute(async () => { throw safari() })
    await act(async () => { await vi.advanceTimersByTimeAsync(3000) })

    expect(reloads).toBe(1)
    expect(screen.queryByText('XƏTA EKRANI')).toBeNull()
    expect(screen.getByText('GÖZLƏYİR')).toBeTruthy()
  })

  it('after the one reload, a file that still will not load is the error it is', async () => {
    reloadOnceForChunks()
    showRoute(async () => { throw safari() })
    await act(async () => { await vi.advanceTimersByTimeAsync(3000) })

    expect(reloads).toBe(1)
    expect(screen.getByText('XƏTA EKRANI')).toBeTruthy()
  })
})

describe("Vite's own report of a file that did not load (vite:preloadError)", () => {
  const preloadError = (payload: unknown) => {
    const event = new Event('vite:preloadError', { cancelable: true }) as Event & { payload?: unknown }
    event.payload = payload
    window.dispatchEvent(event)
    return event
  }

  it('a stylesheet reloads at once — a retry would draw the screen without it', () => {
    const stop = startChunkRecovery()
    const event = preloadError(new Error('Unable to preload CSS for /assets/hq-x.css'))
    stop()

    expect(reloads).toBe(1)
    expect(event.defaultPrevented).toBe(true)
  })

  it('a script is left to its importer, which tries again first', () => {
    const stop = startChunkRecovery()
    const event = preloadError(safari())
    stop()

    expect(reloads).toBe(0)
    expect(event.defaultPrevented).toBe(false)
  })
})
