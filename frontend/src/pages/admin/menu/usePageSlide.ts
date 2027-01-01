import { useLayoutEffect, useRef, type RefObject } from 'react'

/** The menu's own numbers: --menu-glide and --menu-soft of menu.css. The page has to move together with it. */
const GLIDE_MS = 360
const SOFT = 'cubic-bezier(.4, 0, .2, 1)'

interface Menu {
  /** What the person chose, here or in «Ayarlar». */
  wish: boolean
  /** What is on the screen: a phone never shows the narrow menu. */
  isNarrow: boolean
}

/**
 * Moves the page with the edge of the menu when the person changes the menu's width.
 *
 * The page takes its new width at once and is then only shifted, which costs the browser nothing. With a margin that
 * changed on every frame a table of two hundred rows was laid out anew each time, and the menu moved in jerks.
 * A window that merely became smaller moves nothing.
 */
export function usePageSlide({ wish, isNarrow }: Menu, menu: RefObject<HTMLElement | null>, page: RefObject<HTMLElement | null>) {
  const before = useRef({ wish, isNarrow })

  useLayoutEffect(() => {
    const isAsked = before.current.wish !== wish && before.current.isNarrow !== isNarrow
    before.current = { wish, isNarrow }
    if (!isAsked) return
    // Maps measure themselves only when the window changes, and would show a grey band.
    const frame = requestAnimationFrame(() => window.dispatchEvent(new Event('resize')))
    const main = page.current
    const app = main?.parentElement
    const isStill = window.matchMedia?.('(prefers-reduced-motion: reduce)').matches ?? true
    if (!main?.animate || !app || !menu.current || isStill) return () => cancelAnimationFrame(frame)

    const shift = menu.current.offsetWidth - parseFloat(getComputedStyle(main).marginLeft)
    // Shifted, the page sticks out on the right for a moment: that must not bring a scroll bar.
    app.style.overflowX = 'clip'
    const slide = main.animate([{ transform: `translateX(${shift}px)` }, { transform: 'none' }], { duration: GLIDE_MS, easing: SOFT })
    slide.onfinish = () => { app.style.overflowX = '' }
    return () => {
      cancelAnimationFrame(frame)
      slide.cancel()
      app.style.overflowX = ''
    }
  }, [wish, isNarrow, menu, page])
}
