import { useEffect, useState } from 'react'

/** How this person keeps the menu. Remembered in the browser only: nothing of it goes to the server. */
export interface MenuPrefs {
  /** Only icons. */
  narrow: boolean
  /** Titles of the groups the person has folded. All are open until then. */
  folded: string[]
}

export const MENU_PREFS_KEY = 'qrlog.panel.menu'
const FIRST_VISIT: MenuPrefs = { narrow: false, folded: [] }

export function readMenuPrefs(): MenuPrefs {
  try {
    const saved = JSON.parse(localStorage.getItem(MENU_PREFS_KEY) ?? 'null') as Partial<MenuPrefs> | null
    if (!saved) return FIRST_VISIT
    return {
      narrow: saved.narrow === true,
      folded: Array.isArray(saved.folded) ? saved.folded.filter((title) => typeof title === 'string') : [],
    }
  } catch {
    return FIRST_VISIT // no storage, or something else wrote there
  }
}

export function useMenuPrefs() {
  const [prefs, setPrefs] = useState(readMenuPrefs)

  function update(change: Partial<MenuPrefs>) {
    const next = { ...prefs, ...change }
    setPrefs(next)
    try {
      localStorage.setItem(MENU_PREFS_KEY, JSON.stringify(next))
    } catch {
      // Storage is full or refused: the choice lasts until the page is closed.
    }
  }

  return { prefs, update }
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
