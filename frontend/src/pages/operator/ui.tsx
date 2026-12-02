import { useEffect, useId, useLayoutEffect, useRef, useState, type CSSProperties, type ReactNode, type RefObject } from 'react'
import { ICONS, type IconName } from './assets'
import { fmtDate, fmtDayMonth, toCompanyInputValue } from '../../lib/format'

/**
 * The small pieces every screen of the redesigned operator console is drawn from — icons, status pills,
 * checkboxes, the dialog and the anchored menu. Kept apart from the pages so the list, the details and the
 * form cannot drift into three slightly different pills.
 */

/** One of the design's own icon files, at its own size. */
export function Icon({ name, className, alt = '', style }: { name: IconName; className?: string; alt?: string; style?: CSSProperties }) {
  return <img src={ICONS[name]} alt={alt} aria-hidden={alt ? undefined : true} className={`opx-ico${className ? ` ${className}` : ''}`} style={style} draggable={false} />
}

/** The same file painted in the current text colour — for icons whose colour follows a state. */
export function MaskIcon({ name, size = 20 }: { name: IconName; size?: number }) {
  return (
    <span
      className="opx-mask"
      aria-hidden="true"
      style={{ width: size, height: size, ['--ico' as string]: `url("${ICONS[name]}")` }}
    />
  )
}

export function StatusPill({ active, plain = false }: { active: boolean; plain?: boolean }) {
  if (plain) return <span className={`opx-pill plain ${active ? 'active' : 'passive'}`}>{active ? 'Aktiv' : 'Passiv'}</span>
  return (
    <span className={`opx-pill ${active ? 'active' : 'passive'}`}>
      <Icon name={active ? 'dotActive' : 'dotPassive'} />
      {active ? 'Aktiv' : 'Passiv'}
    </span>
  )
}

/** A checkbox as the design draws it: 18px, radius 4, a white tick on blue — and a dash for «some». */
export function Check({ checked, some = false, onChange, label }: {
  checked: boolean
  some?: boolean
  onChange: (next: boolean) => void
  label: string
}) {
  return (
    <button
      type="button"
      role="checkbox"
      aria-checked={some && !checked ? 'mixed' : checked}
      aria-label={label}
      className={`opx-check${checked ? ' on' : some ? ' some' : ''}`}
      onClick={(e) => { e.stopPropagation(); onChange(!checked) }}
    >
      {checked && <Icon name="checkWhite14" />}
    </button>
  )
}

/** A native select dressed as the design's dropdown. */
export function SelectBox({ value, onChange, children, label, on = false, small = false, style }: {
  value: string
  onChange: (v: string) => void
  children: ReactNode
  label: string
  on?: boolean
  small?: boolean
  style?: CSSProperties
}) {
  return (
    <span className={`opx-select-wrap${small ? ' sm' : ''}`} style={style}>
      <select
        className={`opx-select${on ? ' on' : ''}${small ? ' sm' : ''}`}
        value={value}
        aria-label={label}
        onChange={(e) => onChange(e.target.value)}
        style={style?.width ? { width: '100%' } : undefined}
      >
        {children}
      </select>
      <Icon name={small ? 'chevronDownSm' : 'chevronDown'} />
    </span>
  )
}

/**
 * The dialog («Passiv etmə dialoqu» and every other modal on these screens). Rendered in place rather than
 * through a portal so it inherits the panel's tokens; it is fixed-position, so it still covers the page.
 * Escape and the backdrop close it, focus moves into it, and back to where it came from when it closes.
 */
export function Modal({ onClose, children, wide = false, labelledBy }: {
  onClose: () => void
  children: ReactNode
  wide?: boolean
  labelledBy?: string
}) {
  const box = useRef<HTMLDivElement>(null)
  useEffect(() => {
    const previous = document.activeElement as HTMLElement | null
    const first = box.current?.querySelector<HTMLElement>('input, select, textarea, button:not([disabled])')
    first?.focus()
    function onKey(e: KeyboardEvent) {
      if (e.key === 'Escape') onClose()
    }
    document.addEventListener('keydown', onKey)
    const overflow = document.body.style.overflow
    document.body.style.overflow = 'hidden'
    return () => {
      document.removeEventListener('keydown', onKey)
      document.body.style.overflow = overflow
      previous?.focus?.()
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  return (
    <div className="opx-modal-root" onMouseDown={(e) => { if (e.target === e.currentTarget) onClose() }}>
      <div ref={box} className={`opx-modal${wide ? ' wide' : ''}`} role="dialog" aria-modal="true" aria-labelledby={labelledBy}>
        {children}
      </div>
    </div>
  )
}

/** A stable id for a dialog's heading. */
export function useDialogId() {
  return `opx-dlg-${useId().replace(/:/g, '')}`
}

export interface MenuItem {
  label: string
  onClick: () => void
  hidden?: boolean
  disabled?: boolean
  danger?: boolean
  title?: string
}

/**
 * The «…» menu of a row. Fixed-position under its button, so the list card's rounded clipping cannot cut it
 * off, and flipped upwards when there is no room below.
 */
export function ActionMenu({ items, label }: { items: MenuItem[]; label: string }) {
  const [open, setOpen] = useState(false)
  const button = useRef<HTMLButtonElement>(null)
  const menu = useRef<HTMLDivElement>(null)
  const [pos, setPos] = useState<{ top: number; left: number } | null>(null)
  const visible = items.filter((i) => !i.hidden)

  useLayoutEffect(() => {
    if (!open || !button.current) return
    const place = () => {
      const r = button.current!.getBoundingClientRect()
      const h = menu.current?.offsetHeight ?? 0
      const w = menu.current?.offsetWidth ?? 240
      const below = r.bottom + 6 + h <= window.innerHeight - 8
      setPos({
        top: below ? r.bottom + 6 : Math.max(8, r.top - 6 - h),
        left: Math.max(8, Math.min(r.right - w, window.innerWidth - w - 8)),
      })
    }
    place()
    window.addEventListener('resize', place)
    window.addEventListener('scroll', place, true)
    return () => {
      window.removeEventListener('resize', place)
      window.removeEventListener('scroll', place, true)
    }
  }, [open])

  useEffect(() => {
    if (!open) return
    function onDown(e: MouseEvent) {
      if (menu.current?.contains(e.target as Node) || button.current?.contains(e.target as Node)) return
      setOpen(false)
    }
    function onKey(e: KeyboardEvent) {
      if (e.key === 'Escape') { setOpen(false); button.current?.focus() }
    }
    document.addEventListener('mousedown', onDown)
    document.addEventListener('keydown', onKey)
    return () => {
      document.removeEventListener('mousedown', onDown)
      document.removeEventListener('keydown', onKey)
    }
  }, [open])

  if (visible.length === 0) return <span className="opx-icon-btn" aria-hidden="true" />

  return (
    <>
      <button
        ref={button}
        type="button"
        className="opx-icon-btn"
        aria-label={label}
        aria-haspopup="menu"
        aria-expanded={open}
        onClick={(e) => { e.stopPropagation(); setOpen((v) => !v) }}
      >
        <Icon name="dots" />
      </button>
      {open && (
        <div
          ref={menu}
          role="menu"
          className="opx-pop"
          style={{ position: 'fixed', top: pos?.top ?? -9999, left: pos?.left ?? -9999, minWidth: 240 }}
        >
          {visible.map((item, i) => {
            const previous = visible[i - 1]
            return (
              <div key={item.label}>
                {/* The destructive ones sit apart, under a rule, so «Passiv et» is never one slip from «Plan». */}
                {item.danger && previous && !previous.danger && <div className="opx-pop-sep" />}
                <button
                  type="button"
                  role="menuitem"
                  className="opx-pop-item"
                  disabled={item.disabled}
                  title={item.title}
                  style={item.danger ? { color: '#b6472d' } : item.disabled ? { opacity: .5, cursor: 'not-allowed' } : undefined}
                  onClick={(e) => { e.stopPropagation(); setOpen(false); item.onClick() }}
                >
                  {item.label}
                </button>
              </div>
            )
          })}
        </div>
      )}
    </>
  )
}

/** Closes a popover on an outside click or Escape. */
export function useDismiss(open: boolean, close: () => void, ...refs: RefObject<HTMLElement | null>[]) {
  useEffect(() => {
    if (!open) return
    function onDown(e: MouseEvent) {
      if (refs.some((r) => r.current?.contains(e.target as Node))) return
      close()
    }
    function onKey(e: KeyboardEvent) {
      if (e.key === 'Escape') close()
    }
    document.addEventListener('mousedown', onDown)
    document.addEventListener('keydown', onKey)
    return () => {
      document.removeEventListener('mousedown', onDown)
      document.removeEventListener('keydown', onKey)
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open])
}

// ── dates ──────────────────────────────────────────────────────────────────────────────────────

/** Baku's today as yyyy-MM-dd — the console is read in Baku and so are the scans. */
export function bakuToday(): string {
  return toCompanyInputValue(new Date().toISOString()).slice(0, 10)
}

/** "2026-11-30" → "30 noyabr 2026". */
export function fmtLongDay(dateOnly: string | null | undefined): string {
  if (!dateOnly) return '—'
  return `${fmtDayMonth(dateOnly)} ${dateOnly.slice(0, 4)}`
}

/** An instant → its Baku day as "30.11.2026". */
export function fmtDayOfInstant(iso: string | null | undefined): string {
  if (!iso) return '—'
  return fmtDate(toCompanyInputValue(iso).slice(0, 10))
}

/** An instant → its Baku day as yyyy-MM-dd. */
export function dayOfInstant(iso: string): string {
  return toCompanyInputValue(iso).slice(0, 10)
}

/** Whole days between two yyyy-MM-dd days (b − a). */
export function daysBetween(a: string, b: string): number {
  return Math.round((Date.parse(`${b}T00:00:00Z`) - Date.parse(`${a}T00:00:00Z`)) / 86_400_000)
}

/** «1 176» — thousands spaced the Azerbaijani way, as the design prints them. Not toLocaleString: what
 *  az-AZ groups with differs between browsers (a dot in one, a narrow space in another). */
export function fmtCount(n: number): string {
  return String(Math.trunc(n)).replace(/\B(?=(\d{3})+(?!\d))/g, ' ')
}
