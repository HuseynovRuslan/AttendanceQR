// @vitest-environment jsdom
import { mkdtempSync, readFileSync, rmdirSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { resolve } from 'node:path'
import { createElement } from 'react'
import { createRoot } from 'react-dom/client'
import { flushSync } from 'react-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import profiles from './ios-profiles.json'
import { iosProfileGuard } from './ios-vite-plugin'

const filename = 'QRLog-Winter-Intro.png'
const script = readFileSync('ios/winter-start.js', 'utf8')
const start = new Function(script)
let root: HTMLElement

beforeEach(() => {
  root = document.createElement('div')
  root.id = 'root'
  document.body.append(root)
  vi.stubGlobal('Capacitor', { isNativePlatform: () => true, getPlatform: () => 'ios' })
})
afterEach(() => {
  root.replaceChildren()
  root.remove()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
  history.replaceState(null, '', '/')
})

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
    const html = hook('transformIndexHtml', '<div id="root"></div>')
    if (name === 'test') {
      expect(emitFile).toHaveBeenCalledTimes(1)
      const { source, ...asset } = emitFile.mock.calls[0][0]
      expect(asset).toEqual({ type: 'asset', fileName: filename })
      expect(Buffer.compare(source, readFileSync('ios/' + filename))).toBe(0)
      expect(html).toMatchObject({ tags: [{ tag: 'script', children: script, injectTo: 'body' }] })
    } else {
      expect(emitFile).not.toHaveBeenCalled()
      expect(html).toBeUndefined()
    }
  })

  it.each(['web', 'android'])('never starts in %s', platform => {
    vi.stubGlobal('Capacitor', { isNativePlatform: () => platform !== 'web', getPlatform: () => platform })
    start()
    expect(root.childElementCount).toBe(0)
  })

  it('skips direct navigation and reloads', () => {
    history.replaceState(null, '', '/scan')
    start()
    expect(root.childElementCount).toBe(0)
    history.replaceState(null, '', '/')
    vi.stubGlobal('performance', { getEntriesByType: () => [{ type: 'reload' }] })
    start()
    expect(root.childElementCount).toBe(0)
  })

  it('lets the first React commit replace all decoration even before the image loads', () => {
    start()
    expect(root.querySelector('img')?.getAttribute('src')).toBe('/' + filename)
    expect(root.querySelectorAll('svg.snow')).toHaveLength(6)
    expect(root.querySelectorAll('i.snow')).toHaveLength(20)
    expect(root.querySelector('style')?.textContent).toContain('prefers-reduced-motion: no-preference')
    const app = createRoot(root)
    flushSync(() => app.render(createElement('button', null, 'Scan')))
    expect(root.innerHTML).toBe('<button>Scan</button>')
    start()
    expect(root.innerHTML).toBe('<button>Scan</button>')
    app.unmount()
  })

  it.each(['image', 'error', 'pagehide', 'visibilitychange'])('removes on %s and never replays on return', cause => {
    start()
    if (cause === 'image') root.querySelector('img')!.dispatchEvent(new Event('error'))
    else if (cause === 'visibilitychange') document.dispatchEvent(new Event(cause))
    else window.dispatchEvent(new Event(cause))
    window.dispatchEvent(new Event('pageshow'))
    expect(root.childElementCount).toBe(0)
  })
})
