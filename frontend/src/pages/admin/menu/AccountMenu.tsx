import { useRef, useState } from 'react'
import { useLocation, useNavigate } from 'react-router-dom'
import { useAuth } from '../../../auth/AuthContext'
import { IconDots, IconLogout } from '../../../components/icons'
import { IconCircleHelp, IconSettings } from '../../../components/panelIcons'
import { MenuFlyout } from './MenuFlyout'

const SETTINGS = '/admin/settings'
const ROLE_DOT: Record<string, string> = { Admin: '#F59E0B', Manager: '#7CB342' }

interface Props {
  roleLabel: string
  isNarrow: boolean
  onHelp: () => void
}

/** The foot of the menu: who is signed in and with what role. Behind the three dots: help, settings and the way out. */
export function AccountMenu({ roleLabel, isNarrow, onHelp }: Props) {
  const { role, email, logout } = useAuth()
  const navigate = useNavigate()
  const { pathname } = useLocation()
  const [isOpen, setIsOpen] = useState(false)
  const button = useRef<HTMLButtonElement>(null)
  const who = email ?? '—'

  const rows = [
    { label: 'Ayarlar', Icon: IconSettings, onSelect: () => navigate(SETTINGS) },
    { label: 'Kömək', Icon: IconCircleHelp, onSelect: onHelp },
    { label: 'Çıxış', words: 'Hesabdan çıxış', Icon: IconLogout, onSelect: logout },
  ]

  function choose(onSelect: () => void) {
    // The row goes with the list: what opens next («Kömək») gives the focus back to the button.
    button.current?.focus()
    setIsOpen(false)
    onSelect()
  }

  return (
    <>
      <button
        ref={button}
        type="button"
        className={`nav-item account${pathname === SETTINGS ? ' active' : ''}`}
        aria-expanded={isOpen}
        title={isNarrow ? `${who} · ${roleLabel}` : 'Ayarlar, kömək, çıxış'}
        onClick={() => setIsOpen((is) => !is)}
      >
        <IconDots />
        <span className="nav-label">
          <span className="role-name">{who}</span>
          <span className="role-area">
            <span className="role-dot" style={{ background: ROLE_DOT[role ?? ''] ?? '#7CB342' }} />
            {roleLabel}
          </span>
        </span>
      </button>
      {isOpen && (
        <MenuFlyout anchor={button} label="Hesab" side={isNarrow ? 'beside' : 'above'} onClose={() => setIsOpen(false)}>
          {rows.map(({ label, words, Icon, onSelect }) => (
            <button key={label} type="button" className="nav-item" onClick={() => choose(onSelect)}>
              <Icon />
              <span className="nav-label" data-words={words}>{label}</span>
            </button>
          ))}
        </MenuFlyout>
      )}
    </>
  )
}
