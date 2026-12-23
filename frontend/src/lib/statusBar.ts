import { useEffect } from 'react'
import { SystemBars, SystemBarsStyle } from '@capacitor/core'
import { isIosApp } from './host'

/**
 * For a screen with a dark background, in the iPhone app: turns the clock and the battery white while it is
 * open. The app draws under them, and their usual dark letters would vanish there. Every other screen is
 * light (capacitor.config.ts sets that style at the start). Cosmetic only: a refusal is ignored, and in a
 * browser or on Android nothing happens.
 */
export function useDarkStatusBar(): void {
  useEffect(() => {
    if (!isIosApp()) return
    const paint = (style: SystemBarsStyle) => void SystemBars.setStyle({ style }).catch(() => undefined)
    paint(SystemBarsStyle.Dark) // Capacitor names a style after the background: DARK gives white letters.
    return () => paint(SystemBarsStyle.Light)
  }, [])
}
