// @vitest-environment jsdom
import { act, cleanup, render } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { Theme } from './panelPrefs'
import { useTheme } from './useTheme'

/** The dark look belongs to the panel only: it comes with the panel and leaves with it. */

function Panel({ theme }: { theme: Theme }) {
  useTheme(theme)
  return null
}

const isDark = () => document.body.classList.contains('panel-dark')

/** A computer that is set to dark or light, and that can change its mind. */
function deviceSetTo(dark: boolean) {
  const listeners = new Set<() => void>()
  const query = {
    matches: dark,
    addEventListener: (_: string, tell: () => void) => { listeners.add(tell) },
    removeEventListener: (_: string, tell: () => void) => { listeners.delete(tell) },
  }
  vi.stubGlobal('matchMedia', () => query)
  return {
    turn: (isNowDark: boolean) => act(() => { query.matches = isNowDark; listeners.forEach((tell) => tell()) }),
    listeners,
  }
}

afterEach(() => { cleanup(); vi.unstubAllGlobals() })

describe('the look of the panel', () => {
  it('is light or dark as chosen, whatever the computer is set to', () => {
    deviceSetTo(true)
    const { rerender } = render(<Panel theme="light" />)
    expect(isDark()).toBe(false)
    rerender(<Panel theme="dark" />)
    expect(isDark()).toBe(true)
  })

  it('follows the computer with «Cihaz kimi», also when the computer changes later', () => {
    const device = deviceSetTo(false)
    render(<Panel theme="system" />)
    expect(isDark()).toBe(false)
    device.turn(true)
    expect(isDark()).toBe(true)
  })

  it('is taken off with the panel: login and the employee screens stay light', () => {
    const device = deviceSetTo(true)
    const { unmount } = render(<Panel theme="dark" />)
    expect(isDark()).toBe(true)
    unmount()
    expect(isDark()).toBe(false)
    expect(device.listeners.size).toBe(0)
  })

  it('works in a browser that cannot tell how the computer is set', () => {
    vi.stubGlobal('matchMedia', undefined)
    render(<Panel theme="system" />)
    expect(isDark()).toBe(false)
  })
})
