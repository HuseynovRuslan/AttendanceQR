import { useEffect, useState, useSyncExternalStore } from 'react'

/** How this person keeps the menu. Remembered in the browser only: nothing of it goes to the server. */
export interface MenuPrefs {
  /** Only icons. */
  narrow: boolean
  /** Titles of the groups the person has folded. All are open until then. */
  folded: string[]
}

export const MENU_PREFS_KEY = 'qrlog.panel.menu'
const FIRST_VISIT: MenuPrefs = { narrow: false, folded: [] }

function parse(text: string | null): MenuPrefs {
  try {
    const saved = JSON.parse(text ?? 'null') as Partial<MenuPrefs> | null
    if (!saved) return FIRST_VISIT
    return {
      narrow: saved.narrow === true,
      folded: Array.isArray(saved.folded) ? saved.folded.filter((title) => typeof title === 'string') : [],
    }
  } catch {
    return FIRST_VISIT // something else wrote there
  }
}

/** Kept here when the browser refuses to store: the choice then lasts until the page is closed. */
let unsaved: string | null = null
let last: { text: string | null; prefs: MenuPrefs } = { text: null, prefs: FIRST_VISIT }
const listeners = new Set<() => void>()

function savedText(): string | null {
  if (unsaved !== null) return unsaved
  try {
    return localStorage.getItem(MENU_PREFS_KEY)
  } catch {
    return null
  }
}

export function readMenuPrefs(): MenuPrefs {
  const text = savedText()
  // The same object for the same text, or React would draw without end.
  if (text !== last.text) last = { text, prefs: parse(text) }
  return last.prefs
}

export function updateMenuPrefs(change: Partial<MenuPrefs>) {
  const text = JSON.stringify({ ...readMenuPrefs(), ...change })
  try {
    localStorage.setItem(MENU_PREFS_KEY, text)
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

/** The menu and «Ayarlar» read the same choice, and a change in one is seen in the other at once. */
export function useMenuPrefs(): MenuPrefs {
  return useSyncExternalStore(subscribe, readMenuPrefs)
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
