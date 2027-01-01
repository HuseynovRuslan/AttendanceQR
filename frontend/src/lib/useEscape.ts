import { useEffect, useRef } from 'react'

/** Escape closes a list or a pop-up while it is open, the way a click beside it does. The focus stays on its button. */
export function useEscape(isOpen: boolean, close: () => void) {
  const latest = useRef(close)
  latest.current = close
  useEffect(() => {
    if (!isOpen) return
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') latest.current() }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [isOpen])
}
