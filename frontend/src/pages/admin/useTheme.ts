import { useLayoutEffect } from 'react'
import type { Theme } from './panelPrefs'

const DARK_QUERY = '(prefers-color-scheme: dark)'

/** Puts the dark look (dark.css) on <body> while the panel is open. The other screens of the site stay light. */
export function useTheme(theme: Theme) {
  useLayoutEffect(() => {
    const system = window.matchMedia?.(DARK_QUERY)
    const paint = () => document.body.classList.toggle('panel-dark', theme === 'dark' || (theme === 'system' && !!system?.matches))
    paint()
    system?.addEventListener('change', paint)
    return () => {
      system?.removeEventListener('change', paint)
      document.body.classList.remove('panel-dark')
    }
  }, [theme])
}
