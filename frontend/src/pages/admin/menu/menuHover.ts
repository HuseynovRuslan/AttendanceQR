import { useEffect, useRef, useState, type PointerEvent } from 'react'

/**
 * The menu opens its groups under the mouse as well as on a click. Two ways of it: rows that unfold in the wide menu,
 * and a list beside the strip of icons. A finger has no «over», so for touch only the click counts.
 */

/** The mouse has to stop here for a moment: one that only passes by opens nothing. */
const REST_MS = 160
/** Between the icon and its list there is a gap to cross. */
const LEAVE_MS = 260

/** One thing waits at a time: whatever is asked for later replaces it. */
function useWait() {
  const timer = useRef<number | undefined>(undefined)
  useEffect(() => () => window.clearTimeout(timer.current), [])
  return {
    start(delay: number, action: () => void) {
      window.clearTimeout(timer.current)
      timer.current = window.setTimeout(action, delay)
    },
    cancel() {
      window.clearTimeout(timer.current)
    },
  }
}

function isMouse(event: PointerEvent): boolean {
  return event.pointerType === 'mouse'
}

export interface HoverGroups {
  /** Titles of the groups the mouse has opened. Nothing of it is saved. */
  held: string[]
  onMenuEnter: (event: PointerEvent) => void
  onMenuLeave: (event: PointerEvent) => void
  onHeadEnter: (event: PointerEvent, title: string) => void
  onHeadLeave: () => void
  /** Keeps an open group open while the mouse is in the menu. */
  keep: (title: string) => void
  release: (title: string) => void
}

/**
 * The wide menu. A group opened by the mouse stays open until the mouse has left the whole menu: closing it any sooner
 * would move the rows below it, right under the pointer.
 */
export function useHoverGroups(): HoverGroups {
  const [held, setHeld] = useState<string[]>([])
  const isInside = useRef(false)
  const wait = useWait()

  function hold(title: string) {
    setHeld((titles) => (titles.includes(title) ? titles : [...titles, title]))
  }
  return {
    held,
    onMenuEnter(event) {
      if (!isMouse(event)) return
      isInside.current = true
      wait.cancel()
    },
    onMenuLeave(event) {
      if (!isMouse(event)) return
      isInside.current = false
      wait.start(LEAVE_MS, () => setHeld([]))
    },
    onHeadEnter(event, title) {
      if (isMouse(event)) wait.start(REST_MS, () => hold(title))
    },
    onHeadLeave: wait.cancel,
    keep(title) {
      if (isInside.current) hold(title)
    },
    release(title) {
      wait.cancel()
      setHeld((titles) => titles.filter((one) => one !== title))
    },
  }
}

export interface Flyout {
  title: string | null
  /** Opened by the mouse alone: it goes when the mouse goes, and takes no focus from what the person is typing. */
  isPassing: boolean
  onEnter: (event: PointerEvent, title: string) => void
  onLeave: (event: PointerEvent) => void
  onPress: (title: string) => void
  close: () => void
}

/** The strip of icons: one list at a time beside it. A click keeps the list until a click elsewhere, or Esc. */
export function useFlyout(): Flyout {
  const [shown, setShown] = useState<{ title: string; isPassing: boolean } | null>(null)
  const wait = useWait()
  return {
    title: shown?.title ?? null,
    isPassing: shown?.isPassing ?? false,
    onEnter(event, title) {
      if (!isMouse(event)) return
      if (shown?.title === title) wait.cancel()
      else wait.start(REST_MS, () => setShown({ title, isPassing: true }))
    },
    onLeave(event) {
      if (!isMouse(event)) return
      if (shown?.isPassing) wait.start(LEAVE_MS, () => setShown(null))
      else wait.cancel()
    },
    onPress(title) {
      wait.cancel()
      const isKept = shown?.title === title && !shown.isPassing
      setShown(isKept ? null : { title, isPassing: false })
    },
    close() {
      wait.cancel()
      setShown(null)
    },
  }
}
