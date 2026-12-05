// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { dismissLeftScan, handOverLeftScan, LEFT_SCAN_CHANGED, LEFT_SCAN_KEEP_MS, leftScanFor, noteLeftScanSending } from './leftScan'

/** The page as it is after a reload: this module loaded anew, its memory gone; the tab's sessionStorage kept. */
async function afterReload() {
  vi.resetModules()
  return import('./leftScan')
}

/** The outcome of a scan whose screen was closed before its card came up — kept for the home screen. */
describe('a scan left behind by a closed screen', () => {
  beforeEach(() => {
    dismissLeftScan()
    sessionStorage.clear()
  })

  it('outlives the reload into a new build — which waits for the scan, then comes at once (re-review NIT)', async () => {
    // A new build was published while the scan was on its way; the reload waited for it (bbd3ae3) and followed at once.
    handOverLeftScan('e1', { tone: 'red', title: 'Yeriniz təsdiqlənmədi', detail: 'İş yerindən ~420 m göründünüz' }, true)

    const reloaded = await afterReload()
    expect(reloaded.leftScanFor('e1')).toMatchObject({
      noPhoto: true, card: { tone: 'red', title: 'Yeriniz təsdiqlənmədi', detail: 'İş yerindən ~420 m göründünüz' },
    })
  })

  it('«Anladım» is not undone by a reload, and a scan that was still on its way is not brought back by one', async () => {
    handOverLeftScan('e1', { tone: 'green', title: 'Giriş qeydə alındı' }, false)
    dismissLeftScan()
    expect((await afterReload()).leftScanFor('e1')).toBeNull()

    // Still sending: nothing to show after a reload — the scan did not survive it, so «göndərilir» would never end.
    noteLeftScanSending('e1', false)
    expect((await afterReload()).leftScanFor('e1')).toBeNull()
  })

  it('is «on its way» until it ends, and then says how it ended', () => {
    noteLeftScanSending('e1', true)
    expect(leftScanFor('e1')).toMatchObject({ card: null, noPhoto: true })

    handOverLeftScan('e1', { tone: 'green', title: 'Giriş qeydə alındı', detail: 'Saat 08:55' }, true)
    expect(leftScanFor('e1')).toMatchObject({ noPhoto: true, card: { tone: 'green', title: 'Giriş qeydə alındı', detail: 'Saat 08:55' } })
  })

  it('keeps only what the home screen repeats — never the selfie', () => {
    const card = { tone: 'green' as const, title: 'Giriş qeydə alındı', photo: 'data:image/jpeg;base64,xxx', offerPush: true }
    handOverLeftScan('e1', card, false)
    expect(leftScanFor('e1')?.card).toEqual({ tone: 'green', title: 'Giriş qeydə alındı', detail: undefined, note: undefined, warn: undefined })
  })

  it('is shown only to the person whose scan it was — a brigade shares one phone', () => {
    handOverLeftScan('e1', { tone: 'red', title: 'Yeriniz təsdiqlənmədi' }, false)
    expect(leftScanFor('e2')).toBeNull()
    expect(leftScanFor('e1')).not.toBeNull()
  })

  it('is no longer news after half an hour', () => {
    handOverLeftScan('e1', { tone: 'green', title: 'Giriş qeydə alındı' }, false)
    expect(leftScanFor('e1', Date.now() + LEFT_SCAN_KEEP_MS + 1)).toBeNull()
  })

  it('tells a screen already showing it, every time it changes', () => {
    let heard = 0
    const hear = () => { heard++ }
    window.addEventListener(LEFT_SCAN_CHANGED, hear)
    noteLeftScanSending('e1', false)
    handOverLeftScan('e1', { tone: 'green', title: 'Giriş qeydə alındı' }, false)
    dismissLeftScan()
    window.removeEventListener(LEFT_SCAN_CHANGED, hear)

    expect(heard).toBe(3)
    expect(leftScanFor('e1')).toBeNull()
  })
})
