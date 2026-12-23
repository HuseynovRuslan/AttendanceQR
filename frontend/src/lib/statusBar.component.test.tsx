// @vitest-environment jsdom
// The clock over a dark screen in the iPhone app (lib/statusBar.ts).
import { createElement } from 'react'
import { createRoot } from 'react-dom/client'
import { flushSync } from 'react-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const setStyle = vi.hoisted(() => vi.fn())
const ios = vi.hoisted(() => ({ value: true }))
vi.mock('@capacitor/core', () => ({
  SystemBars: { setStyle },
  SystemBarsStyle: { Dark: 'DARK', Light: 'LIGHT', Default: 'DEFAULT' },
}))
vi.mock('./host', () => ({ isIosApp: () => ios.value }))

import { useDarkStatusBar } from './statusBar'

function Dark() {
  useDarkStatusBar()
  return null
}
function openAndClose() {
  const app = createRoot(document.createElement('div'))
  flushSync(() => app.render(createElement(Dark)))
  flushSync(() => app.unmount())
}

beforeEach(() => { setStyle.mockResolvedValue(undefined) })
afterEach(() => { vi.clearAllMocks(); ios.value = true })

describe('the clock over a dark screen', () => {
  it('white while the screen is open, dark again after it', () => {
    openAndClose()
    expect(setStyle.mock.calls).toEqual([[{ style: 'DARK' }], [{ style: 'LIGHT' }]])
  })

  it('a refusal is ignored', async () => {
    setStyle.mockRejectedValue(new Error('not implemented'))
    openAndClose()
    await Promise.resolve()
    expect(setStyle).toHaveBeenCalledTimes(2)
  })

  it('a browser and Android are left alone', () => {
    ios.value = false
    openAndClose()
    expect(setStyle).not.toHaveBeenCalled()
  })
})
