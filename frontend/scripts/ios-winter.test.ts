// @vitest-environment jsdom
import { mkdtempSync, readFileSync, rmdirSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { resolve } from 'node:path'
import { createElement } from 'react'
import { createRoot } from 'react-dom/client'
import { flushSync } from 'react-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import profiles from './ios-profiles.json'
import { edgeToEdge, iosProfileGuard } from './ios-vite-plugin'

const filename = 'QRLog-Winter-Intro.png'
const script = readFileSync('ios/winter-start.js', 'utf8')
/** Runs the script at an address of our choice: jsdom cannot open Capacitor's own, which has an empty path. */
const start = (pathname = '') => new Function('location', script)({ pathname })
const page = readFileSync('index.html', 'utf8')
const sky = () => document.getElementById('qrlog-winter')
let root: HTMLElement
let visibility: DocumentVisibilityState

beforeEach(() => {
  vi.useFakeTimers()
  visibility = 'visible'
  vi.spyOn(document, 'visibilityState', 'get').mockImplementation(() => visibility)
  root = document.createElement('div')
  root.id = 'root'
  document.body.append(root)
  vi.stubGlobal('Capacitor', { isNativePlatform: () => true, getPlatform: () => 'ios' })
})
afterEach(() => {
  vi.runAllTimers()
  sky()?.remove()
  root.remove()
  vi.useRealTimers()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

const pictureLoads = () => sky()!.querySelector('img')!.dispatchEvent(new Event('load'))
const setVisibility = (state: DocumentVisibilityState) => {
  visibility = state
  document.dispatchEvent(new Event('visibilitychange'))
}
/** MutationObserver answers in a microtask, which fake timers do not run by themselves. */
const settle = () => vi.advanceTimersByTimeAsync(0)
async function drawApp() {
  const app = createRoot(root)
  flushSync(() => app.render(createElement('button', null, 'Scan')))
  await settle()
  return app
}

describe('winter test profile', () => {
  it.each(['test', 'release', 'web'] as const)('isolates the %s build', name => {
    const env = name === 'web' ? {} : { QRLOG_IOS_PROFILE: name, VITE_API_URL: profiles[name].apiOrigin }
    const plugin = iosProfileGuard({ env })
    const emitFile = vi.fn()
    const hook = (key: keyof typeof plugin, ...args: unknown[]) =>
      (plugin[key] as (...args: unknown[]) => unknown).call({ emitFile }, ...args)
    const outDir = mkdtempSync(resolve(tmpdir(), 'qrlog-winter-'))
    try {
      hook('config', { build: { outDir } })
      hook('configResolved', { root: resolve('.'), build: { outDir }, env, isProduction: true })
    } finally {
      rmdirSync(outDir)
    }
    hook('generateBundle')
    const html = hook('transformIndexHtml', page)
    if (name === 'web') {
      expect(emitFile).not.toHaveBeenCalled()
      expect(html).toBeUndefined()
      return
    }
    // Both iPhone profiles draw edge to edge; only the test one has the seasonal picture.
    const text = name === 'test' ? (html as { html: string }).html : html as string
    expect(text).toContain('<html lang="az" class="ios-app">')
    expect(text).toMatch(/<meta name="viewport" content="[^"]+, viewport-fit=cover" \/>/)
    if (name === 'test') {
      expect(emitFile).toHaveBeenCalledTimes(1)
      const { source, ...asset } = emitFile.mock.calls[0][0]
      expect(asset).toEqual({ type: 'asset', fileName: filename })
      expect(Buffer.compare(source, readFileSync('ios/' + filename))).toBe(0)
      expect(html).toMatchObject({ tags: [{ tag: 'script', children: script, injectTo: 'body' }] })
    } else {
      expect(emitFile).not.toHaveBeenCalled()
      expect(text).not.toContain('qrlog-winter')
    }
  })

  it('refuses a page it cannot draw edge to edge', () => {
    expect(() => edgeToEdge(page.replace('lang="az"', 'lang="en"'))).toThrow(/index.html changed/)
    expect(() => edgeToEdge(page.replace('name="viewport"', 'name="other"'))).toThrow(/index.html changed/)
    expect(() => edgeToEdge(edgeToEdge(page))).toThrow(/index.html changed/)
    expect(page).not.toContain('viewport-fit') // the website keeps its own page
  })

  it.each(['web', 'android'])('never starts in %s', platform => {
    vi.stubGlobal('Capacitor', { isNativePlatform: () => platform !== 'web', getPlatform: () => platform })
    start()
    expect(sky()).toBeNull()
  })

  it('starts at the address Capacitor opens, which has no path at all', () => {
    expect(new URL('capacitor://localhost').pathname).toBe('')
    start(new URL('capacitor://localhost').pathname)
    expect(sky()).not.toBeNull()
  })

  it('skips direct navigation, reloads and an app that is already drawn', async () => {
    start('/scan')
    expect(sky()).toBeNull()
    vi.stubGlobal('performance', { getEntriesByType: () => [{ type: 'reload' }] })
    start()
    expect(sky()).toBeNull()
    vi.stubGlobal('performance', {})
    const app = await drawApp()
    start()
    expect(sky()).toBeNull()
    app.unmount()
  })

  it('stays 1.5 seconds after the picture is there, over an app that is already drawn', async () => {
    start('/')
    expect(sky()!.querySelector('img')!.getAttribute('src')).toBe('/' + filename)
    expect(sky()!.querySelectorAll('svg.snow')).toHaveLength(6)
    expect(sky()!.querySelectorAll('i.snow')).toHaveLength(20)
    expect(sky()!.querySelector('style')!.textContent).toContain('prefers-reduced-motion: no-preference')
    const app = await drawApp()
    expect(root.innerHTML).toBe('<button>Scan</button>') // React owns #root alone: nothing of ours is in it.
    await vi.advanceTimersByTimeAsync(300)
    pictureLoads()
    await vi.advanceTimersByTimeAsync(1499)
    expect(sky()!.className).toBe('')
    await vi.advanceTimersByTimeAsync(1)
    expect(sky()!.className).toBe('leaving')
    await vi.advanceTimersByTimeAsync(200)
    expect(sky()).toBeNull()
    app.unmount()
  })

  it('waits for a slow app, and lets go the moment it draws', async () => {
    start()
    pictureLoads()
    await vi.advanceTimersByTimeAsync(2500)
    expect(sky()!.className).toBe('')
    const app = await drawApp()
    expect(sky()!.className).toBe('leaving')
    app.unmount()
  })

  it.each([['a picture that never loads', false], ['an app that never draws', true]])('is gone after 4 seconds: %s', async (_, loads) => {
    start()
    if (loads) pictureLoads()
    await vi.advanceTimersByTimeAsync(3999)
    expect(sky()).not.toBeNull()
    await vi.advanceTimersByTimeAsync(1)
    expect(sky()).toBeNull()
  })

  it.each(['image', 'error', 'unhandledrejection', 'pagehide', 'hidden'])('removes at once on %s and never replays on return', cause => {
    start()
    if (cause === 'image') sky()!.querySelector('img')!.dispatchEvent(new Event('error'))
    else if (cause === 'hidden') setVisibility('hidden')
    else window.dispatchEvent(new Event(cause))
    expect(sky()).toBeNull()
    setVisibility('visible')
    window.dispatchEvent(new Event('pageshow'))
    expect(sky()).toBeNull()
  })

  it('an error after the app has drawn does not cut it short', async () => {
    start()
    pictureLoads()
    const app = await drawApp()
    window.dispatchEvent(new Event('error'))
    window.dispatchEvent(new Event('unhandledrejection'))
    expect(sky()).not.toBeNull()
    app.unmount()
  })

  it('at launch the page may still count as hidden: the time starts when it is seen', async () => {
    visibility = 'hidden'
    start()
    pictureLoads()
    const app = await drawApp()
    await vi.advanceTimersByTimeAsync(1000)
    setVisibility('visible')
    await vi.advanceTimersByTimeAsync(1499)
    expect(sky()!.className).toBe('')
    await vi.advanceTimersByTimeAsync(201)
    expect(sky()).toBeNull()
    app.unmount()
  })
})
