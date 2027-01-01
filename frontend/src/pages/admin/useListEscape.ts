import { useEffect } from 'react'

/**
 * Escape in an open list closes the list and nothing else. The panel draws its lists inside the page, so the key also
 * reaches the window: a drawer with a half-filled form closed together with the list. A list drawn by the browser
 * itself never sends the key to the page, and `option` is never the target there.
 */
export function useListEscape() {
  useEffect(() => {
    const keepWindowOpen = (event: KeyboardEvent) => {
      if (event.key === 'Escape' && event.target instanceof HTMLOptionElement) event.stopImmediatePropagation()
    }
    window.addEventListener('keydown', keepWindowOpen, true)
    return () => window.removeEventListener('keydown', keepWindowOpen, true)
  }, [])
}
