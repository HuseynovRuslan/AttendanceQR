import { useEffect, useLayoutEffect, useRef, useState, type ComponentType, type CSSProperties, type SVGProps } from 'react'
import { NavLink, useLocation } from 'react-router-dom'
import { IconChevronDown } from '../../../components/icons'
import { MenuFlyout } from './MenuFlyout'
import { useFlyout, type Flyout, type HoverGroups } from './menuHover'
import type { PanelPrefs } from '../panelPrefs'

type Icon = ComponentType<SVGProps<SVGSVGElement>>
export interface MenuLink { to: string; label: string; Icon: Icon }
/** `Icon` stands for the whole group in the narrow menu; the first group has no title and shows its rows there. */
export interface MenuGroup { title: string | null; Icon?: Icon; links: MenuLink[] }
type Counts = Record<string, number | undefined>

/** A moment more than a group takes to unfold (menu.css). */
const UNFOLD_MS = 300

interface Props {
  groups: MenuGroup[]
  counts: Counts
  isNarrow: boolean
  folded: string[]
  update: (change: Partial<PanelPrefs>) => void
  hover: HoverGroups
}

export function MenuGroups({ groups, counts, isNarrow, folded, update, hover }: Props) {
  const { pathname } = useLocation()
  const flyout = useFlyout()
  const closeFlyout = useRef(flyout.close)
  // A list beside the narrow menu belongs to the page it was opened on.
  useEffect(() => closeFlyout.current(), [pathname, isNarrow])

  return groups.map((group) => {
    if (group.title === null) {
      return (
        <div key="top" className="nav-section nav-top">
          {group.links.map((link) => <MenuRow key={link.to} link={link} count={counts[link.to]} isNarrow={isNarrow} />)}
        </div>
      )
    }
    return <NamedGroup key={group.title} group={group} title={group.title} {...{ counts, isNarrow, folded, update, hover, flyout }} />
  })
}

/** Still in the page, so that it can fold and unfold, but out of reach of Tab, clicks and screen readers. */
function reachable(isReachable: boolean) {
  return (element: HTMLElement | null) => { element?.toggleAttribute('inert', !isReachable) }
}

export function CountBadge({ count }: { count: number | undefined }) {
  if (!count || count <= 0) return null
  return <span className="nav-badge">{count > 99 ? '99+' : count}</span>
}

function MenuRow({ link, count, isNarrow = false, onClick }: { link: MenuLink; count?: number; isNarrow?: boolean; onClick?: () => void }) {
  const { to, label, Icon } = link
  return (
    <NavLink
      to={to}
      end={to === '/admin/approvals'}
      onClick={onClick}
      title={isNarrow ? label : undefined}
      className={({ isActive }) => `nav-item${isActive ? ' active' : ''}`}
    >
      <Icon />
      <span className="nav-label">{label}</span>
      <CountBadge count={count} />
      {isNarrow && !!count && <span className="nav-dot" />}
    </NavLink>
  )
}

interface GroupProps extends Omit<Props, 'groups'> { group: MenuGroup; title: string; flyout: Flyout }

/**
 * A group with a name. Its rows fold under the name in the wide menu and stand in a list beside the narrow one; a click
 * and the mouse resting on it open both. The group of the page on screen is open however the person left it.
 */
function NamedGroup({ group, title, counts, isNarrow, folded, update, hover, flyout }: GroupProps) {
  const { pathname } = useLocation()
  const section = useRef<HTMLDivElement>(null)
  const button = useRef<HTMLButtonElement>(null)
  const hasCurrent = group.links.some((link) => pathname === link.to || pathname.startsWith(`${link.to}/`))
  const [closedHere, setClosedHere] = useState(false)
  useEffect(() => setClosedHere(false), [pathname])

  const isPinned = hasCurrent ? !closedHere : !folded.includes(title)
  const isOpen = !isNarrow && (isPinned || hover.held.includes(title))
  const hasFlyout = isNarrow && flyout.title === title
  const waiting = group.links.reduce((sum, link) => sum + (counts[link.to] ?? 0), 0)
  const { Icon } = group

  // A page of another group was opened from here: this one folds only when the mouse has left the menu.
  const wasOpenForPage = useRef(false)
  useLayoutEffect(() => {
    if (wasOpenForPage.current && !hasCurrent && !isPinned) hover.keep(title)
    wasOpenForPage.current = hasCurrent && isPinned
  })

  /** A group that only the mouse holds open is kept by the first click; the next one folds it. */
  function onPress() {
    if (isNarrow) {
      flyout.onPress(title)
      return
    }
    const willBeOpen = !isPinned
    if (hasCurrent) setClosedHere(!willBeOpen)
    if (!willBeOpen) hover.release(title)
    const others = folded.filter((one) => one !== title)
    update({ folded: willBeOpen ? others : [...others, title] })
    // The last groups unfold below the edge of a low window.
    if (willBeOpen) window.setTimeout(() => section.current?.scrollIntoView?.({ block: 'nearest' }), UNFOLD_MS)
  }

  return (
    <div
      ref={section}
      className={`nav-section${isOpen ? ' is-open' : ''}${hasCurrent ? ' has-current' : ''}`}
      onPointerEnter={isNarrow ? (event) => flyout.onEnter(event, title) : undefined}
      onPointerLeave={isNarrow ? flyout.onLeave : undefined}
    >
      <button
        ref={button}
        type="button"
        className="nav-group"
        aria-label={waiting > 0 && !isOpen ? `${title}, gözləyən: ${waiting}` : title}
        aria-expanded={isNarrow ? hasFlyout : isOpen}
        onClick={onPress}
        onPointerEnter={isNarrow ? undefined : (event) => hover.onHeadEnter(event, title)}
        onPointerLeave={isNarrow ? undefined : hover.onHeadLeave}
      >
        {Icon && <Icon className="nav-group-icon" />}
        <span className="nav-section-title">{title}</span>
        {/* Folded, the group still says that something waits inside. */}
        {!isOpen && !isNarrow && <CountBadge count={waiting} />}
        <IconChevronDown className="nav-group-arrow" />
        {isNarrow && waiting > 0 && <span className="nav-dot" />}
      </button>
      <div ref={reachable(isOpen)} className="nav-fold">
        <div className="nav-clip">
          <div className="nav-rows">
            {group.links.map((link, index) => (
              <div key={link.to} className="nav-step" style={{ '--index': index } as CSSProperties}>
                <MenuRow link={link} count={counts[link.to]} />
              </div>
            ))}
          </div>
        </div>
      </div>
      {hasFlyout && (
        <MenuFlyout anchor={button} label={title} isPassing={flyout.isPassing} onClose={flyout.close}>
          {group.links.map((link) => <MenuRow key={link.to} link={link} count={counts[link.to]} onClick={flyout.close} />)}
        </MenuFlyout>
      )}
    </div>
  )
}
