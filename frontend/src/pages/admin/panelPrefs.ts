import { useEffect, useState, useSyncExternalStore } from 'react'
import { LANGS, type Lang } from './lang/languages'

export type Theme = 'light' | 'dark' | 'system'

/** How somebody keeps the panel: «Ayarlar» and the menu. Remembered in the browser only: nothing of it goes to the server. */
export interface PanelPrefs {
  /** The menu shows only icons. */
  narrow: boolean
  /** Titles of the menu's groups the person has folded. All are open until then. */
  folded: string[]
  /** «system»: as the computer or the phone itself is set. */
  theme: Theme
  lang: Lang
}

export const PANEL_PREFS_KEY = 'qrlog.panel'
const FIRST_VISIT: PanelPrefs = { narrow: false, folded: [], theme: 'light', lang: 'az' }
export const THEMES: readonly Theme[] = ['light', 'dark', 'system']

function parse(text: string | null): PanelPrefs {
  try {
    const saved = JSON.parse(text ?? 'null') as Partial<PanelPrefs> | null
    if (!saved) return FIRST_VISIT
    return {
      narrow: saved.narrow === true,
      folded: Array.isArray(saved.folded) ? saved.folded.filter((title) => typeof title === 'string') : [],
      theme: THEMES.find((theme) => theme === saved.theme) ?? FIRST_VISIT.theme,
      lang: LANGS.find((lang) => lang === saved.lang) ?? FIRST_VISIT.lang,
    }
  } catch {
    return FIRST_VISIT // something else wrote there
  }
}

/** Kept here when the browser refuses to store: the choice then lasts until the page is closed. */
let unsaved: string | null = null
let last: { text: string | null; prefs: PanelPrefs } = { text: null, prefs: FIRST_VISIT }
const listeners = new Set<() => void>()

function savedText(): string | null {
  if (unsaved !== null) return unsaved
  try {
    return localStorage.getItem(PANEL_PREFS_KEY)
  } catch {
    return null
  }
}

export function readPanelPrefs(): PanelPrefs {
  const text = savedText()
  // The same object for the same text, or React would draw without end.
  if (text !== last.text) last = { text, prefs: parse(text) }
  return last.prefs
}

export function updatePanelPrefs(change: Partial<PanelPrefs>) {
  const text = JSON.stringify({ ...readPanelPrefs(), ...change })
  try {
    localStorage.setItem(PANEL_PREFS_KEY, text)
    unsaved = null
  } catch {
    unsaved = text
  }
  listeners.forEach((tell) => tell())
}

function subscribe(tell: () => void) {
  listeners.add(tell)
  return () => { listeners.delete(tell) }
}

/** The whole panel reads the same choice, and a change in one place is seen in the others at once. */
export function usePanelPrefs(): PanelPrefs {
  return useSyncExternalStore(subscribe, readPanelPrefs)
}

/** The same width at which theme.css turns the menu into a drawer. */
const DESK_QUERY = '(min-width: 681px)'

/** False on a phone: there the menu is a drawer, always with its words, whatever was chosen on a computer. */
export function useIsDesk(): boolean {
  const [isDesk, setIsDesk] = useState(() => window.matchMedia?.(DESK_QUERY).matches ?? true)
  useEffect(() => {
    const query = window.matchMedia?.(DESK_QUERY)
    if (!query) return
    const onChange = () => setIsDesk(query.matches)
    onChange()
    query.addEventListener('change', onChange)
    return () => query.removeEventListener('change', onChange)
  }, [])
  return isDesk
}
