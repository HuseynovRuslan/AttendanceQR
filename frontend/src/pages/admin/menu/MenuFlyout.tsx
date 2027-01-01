import { useEffect, useLayoutEffect, useRef, useState, type ReactNode, type RefObject } from 'react'
import { createPortal } from 'react-dom'

/** Free space kept to the edge of the window. */
const EDGE = 8
/** Between the icon and the list: past the edge of the narrow menu, not over it. */
const GAP = 18

interface Props {
  /** The icon the list belongs to. */
  anchor: RefObject<HTMLElement | null>
  label: string
  /** Opened by the mouse alone: the focus stays where the person left it. */
  isPassing: boolean
  onClose: () => void
  children: ReactNode
}

/** The rows of one group beside the narrow menu. Drawn into <body>, because the menu scrolls and would cut it off. */
export function MenuFlyout({ anchor, label, isPassing, onClose, children }: Props) {
  const box = useRef<HTMLDivElement>(null)
  const [place, setPlace] = useState({ top: 0, left: 0 })
  const close = useRef(onClose)
  close.current = onClose

  useLayoutEffect(() => {
    function stand() {
      if (!anchor.current || !box.current) return
      const icon = anchor.current.getBoundingClientRect()
      const lowest = window.innerHeight - box.current.offsetHeight - EDGE
      setPlace({ top: Math.max(EDGE, Math.min(icon.top, lowest)), left: icon.right + GAP })
    }
    stand()
    window.addEventListener('resize', stand)
    return () => window.removeEventListener('resize', stand)
  }, [anchor])

  useEffect(() => {
    if (!isPassing) box.current?.querySelector<HTMLElement>('a')?.focus()
  }, [isPassing])

  useEffect(() => {
    const isOurs = (target: EventTarget | null) => target instanceof Node
      && (box.current?.contains(target) || anchor.current?.contains(target))

    function onKeyDown(event: KeyboardEvent) {
      if (event.key !== 'Escape') return
      if (box.current?.contains(document.activeElement)) anchor.current?.focus()
      close.current()
    }
    function onPointerDown(event: PointerEvent) {
      if (!isOurs(event.target)) close.current()
    }
    // Tab out of the last row: a list nobody stands in must not stay over the page.
    function onFocusIn(event: FocusEvent) {
      if (!isPassing && !isOurs(event.target)) close.current()
    }
    document.addEventListener('keydown', onKeyDown)
    document.addEventListener('pointerdown', onPointerDown)
    document.addEventListener('focusin', onFocusIn)
    return () => {
      document.removeEventListener('keydown', onKeyDown)
      document.removeEventListener('pointerdown', onPointerDown)
      document.removeEventListener('focusin', onFocusIn)
    }
  }, [anchor, isPassing])

  return createPortal(
    <div ref={box} className="nav-flyout" style={place} role="group" aria-label={label}>
      <div className="nav-flyout-title">{label}</div>
      {children}
    </div>,
    document.body,
  )
}
