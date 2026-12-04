// @vitest-environment jsdom
import { beforeEach, describe, expect, it } from 'vitest'
import { dismissLeftScan, handOverLeftScan, LEFT_SCAN_CHANGED, LEFT_SCAN_KEEP_MS, leftScanFor, noteLeftScanSending } from './leftScan'

/** The outcome of a scan whose screen was closed before its card came up — kept for the home screen. */
describe('a scan left behind by a closed screen', () => {
  beforeEach(() => dismissLeftScan())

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
