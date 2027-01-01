// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { useState } from 'react'
import { MemoryRouter, Route, Routes, useNavigate } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { IconClock, IconHome, IconUsers } from '../../../components/icons'
import { MenuGroups, type MenuGroup } from './MenuGroups'
import { useHoverGroups } from './menuHover'
import { PANEL_PREFS_KEY, readPanelPrefs, updatePanelPrefs, usePanelPrefs } from '../panelPrefs'

/** The menu's own behaviour: what folds, what is remembered, what the narrow menu offers. Who sees which row is panel.component.test. */

const GROUPS: MenuGroup[] = [
  { title: null, links: [{ to: '/admin/dashboard', label: 'İdarəetmə paneli', Icon: IconHome }] },
  { title: 'İşçilər', Icon: IconUsers, links: [
    { to: '/admin/employees', label: 'İşçilər siyahısı', Icon: IconUsers },
    { to: '/admin/leaves', label: 'Məzuniyyət', Icon: IconClock },
  ] },
  { title: 'Müraciətlər', Icon: IconClock, links: [{ to: '/admin/device-changes', label: 'Cihazlar', Icon: IconClock }] },
]

function Menu() {
  const prefs = usePanelPrefs()
  const hover = useHoverGroups()
  const navigate = useNavigate()
  const [counts] = useState({ '/admin/device-changes': 3 })
  return (
    <aside onPointerEnter={hover.onMenuEnter} onPointerLeave={hover.onMenuLeave} data-testid="menu">
      <button onClick={() => updatePanelPrefs({ narrow: !prefs.narrow })}>en</button>
      <button onClick={() => navigate('/admin/dashboard')}>panelə</button>
      <MenuGroups groups={GROUPS} counts={counts} isNarrow={prefs.narrow} folded={prefs.folded} update={updatePanelPrefs} hover={hover} />
    </aside>
  )
}

const show = (path = '/admin/dashboard') => render(
  <MemoryRouter initialEntries={[path]}><Routes><Route path="*" element={<Menu />} /></Routes></MemoryRouter>,
)
const head = (title: string) => screen.getByRole('button', { name: new RegExp(`^${title}`) })
const isOpen = (title: string) => head(title).getAttribute('aria-expanded') === 'true'
const later = (ms: number) => act(() => { vi.advanceTimersByTime(ms) })

beforeEach(() => { localStorage.clear(); vi.useFakeTimers() })
afterEach(() => { cleanup(); vi.useRealTimers() })

describe('the groups of the menu', () => {
  it('are all open on the first visit, as the menu has always been', () => {
    show()
    expect(isOpen('İşçilər')).toBe(true)
    expect(isOpen('Müraciətlər')).toBe(true)
  })

  it('fold on a click, stay folded after a reload, and say that something waits inside', () => {
    const first = show()
    fireEvent.click(head('Müraciətlər'))
    expect(isOpen('Müraciətlər')).toBe(false)
    first.unmount()

    show()
    expect(isOpen('Müraciətlər')).toBe(false)
    expect(isOpen('İşçilər')).toBe(true)
    expect(head('Müraciətlər').getAttribute('aria-label')).toBe('Müraciətlər, gözləyən: 3')
  })

  it('folded, keep their rows in the page but out of reach', () => {
    const { container } = show()
    fireEvent.click(head('İşçilər'))
    const row = container.querySelector('a[href="/admin/employees"]')!
    expect(row.closest('[inert]')).not.toBeNull()
    fireEvent.click(head('İşçilər'))
    expect(row.closest('[inert]')).toBeNull()
  })

  it('open for the page on screen even if folded, a person’s page under them included', () => {
    localStorage.setItem(PANEL_PREFS_KEY, JSON.stringify({ narrow: false, folded: ['İşçilər'] }))
    show('/admin/employees/42')
    expect(isOpen('İşçilər')).toBe(true)
    fireEvent.click(screen.getByText('panelə'))
    expect(isOpen('İşçilər')).toBe(false)
  })

  it('unfold under a resting mouse, not a passing one, and fold when it has left the menu', () => {
    localStorage.setItem(PANEL_PREFS_KEY, JSON.stringify({ narrow: false, folded: ['İşçilər'] }))
    show()
    fireEvent.pointerEnter(screen.getByTestId('menu'), { pointerType: 'mouse' })
    fireEvent.pointerEnter(head('İşçilər'), { pointerType: 'mouse' })
    later(80)
    expect(isOpen('İşçilər')).toBe(false)
    later(120)
    expect(isOpen('İşçilər')).toBe(true)
    fireEvent.pointerLeave(screen.getByTestId('menu'), { pointerType: 'mouse' })
    later(400)
    expect(isOpen('İşçilər')).toBe(false)
    expect(readPanelPrefs().folded).toEqual(['İşçilər'])
  })
})

describe('the narrow menu', () => {
  const list = () => document.body.querySelector('.nav-flyout')

  it('is remembered, and offers a group’s rows in a list beside its icon', () => {
    show()
    fireEvent.click(screen.getByText('en'))
    expect(readPanelPrefs().narrow).toBe(true)
    expect(list()).toBeNull()
    fireEvent.click(head('İşçilər'))
    expect([...list()!.querySelectorAll('a')].map((a) => a.textContent)).toEqual(['İşçilər siyahısı', 'Məzuniyyət'])
    expect(list()!.contains(document.activeElement)).toBe(true)
  })

  it('closes the list on Esc, on a click elsewhere and when a page is opened from it', () => {
    localStorage.setItem(PANEL_PREFS_KEY, JSON.stringify({ narrow: true, folded: [] }))
    show()
    fireEvent.click(head('İşçilər'))
    fireEvent.keyDown(document.activeElement!, { key: 'Escape' })
    expect(list()).toBeNull()
    expect(document.activeElement).toBe(head('İşçilər'))

    fireEvent.click(head('İşçilər'))
    fireEvent.pointerDown(document.body)
    expect(list()).toBeNull()

    fireEvent.click(head('İşçilər'))
    fireEvent.click(list()!.querySelector('a[href="/admin/leaves"]')!)
    expect(list()).toBeNull()
  })
})

describe('what is remembered', () => {
  it('survives anything else written under its name', () => {
    for (const junk of ['', '{', '"x"', '{"narrow":"yes","folded":"all"}', '{"folded":[1,"Hesabat"]}']) {
      localStorage.setItem(PANEL_PREFS_KEY, junk)
      expect(readPanelPrefs().narrow).toBe(false)
    }
    expect(readPanelPrefs().folded).toEqual(['Hesabat'])
  })
})
