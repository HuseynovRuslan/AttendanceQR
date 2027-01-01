import { useEffect, useRef } from 'react'

const FOCUSABLE = 'a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), summary'

/** The open windows, the last opened at the end. Only that one answers the keyboard. */
const openWindows: symbol[] = []

/**
 * What a drawer or a dialog over the page owes the person: it takes the focus and keeps Tab inside, closes on Esc, holds
 * the page behind it still, and gives the focus back to where it was. The box needs tabIndex={-1}.
 */
export function useModal<Box extends HTMLElement>(onClose: () => void) {
  const box = useRef<Box>(null)
  const close = useRef(onClose)
  close.current = onClose
  // Read while drawing: a field with autoFocus takes the focus before the effects run.
  const opener = useRef(document.activeElement)

  useEffect(() => {
    const cameFrom = opener.current
    const scroll = document.body.style.overflow
    document.body.style.overflow = 'hidden'
    if (!box.current?.contains(document.activeElement)) box.current?.focus()
    return () => {
      document.body.style.overflow = scroll
      if (cameFrom instanceof HTMLElement && cameFrom.isConnected) cameFrom.focus()
    }
  }, [])

  useEffect(() => {
    const me = Symbol('window')
    openWindows.push(me)
    function onKeyDown(event: KeyboardEvent) {
      if (openWindows[openWindows.length - 1] !== me) return
      if (event.key === 'Escape') {
        event.preventDefault()
        close.current()
      }
      if (event.key === 'Tab') keepInside(event, box.current)
    }
    document.addEventListener('keydown', onKeyDown)
    return () => {
      openWindows.splice(openWindows.indexOf(me), 1)
      document.removeEventListener('keydown', onKeyDown)
    }
  }, [])

  return box
}

function keepInside(event: KeyboardEvent, box: HTMLElement | null) {
  const stops = [...(box?.querySelectorAll<HTMLElement>(FOCUSABLE) ?? [])].filter((one) => one.getClientRects().length > 0)
  if (stops.length === 0) return
  const edge = event.shiftKey ? stops[0] : stops[stops.length - 1]
  if (document.activeElement !== edge && box?.contains(document.activeElement)) return
  event.preventDefault()
  const next = event.shiftKey ? stops[stops.length - 1] : stops[0]
  next.focus()
}
