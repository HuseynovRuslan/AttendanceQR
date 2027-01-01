// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { canOpen, PANEL_PAGES } from '../../../lib/panelAccess'
import { HelpDrawer } from './HelpDrawer'
import { HELP_TOPICS } from './helpTopics'
import { SUPPORT_WHATSAPP } from './support'

const now = vi.hoisted(() => ({ role: 'Admin' as 'Admin' | 'Manager' }))
vi.mock('../../../auth/AuthContext', () => ({ useAuth: () => ({ role: now.role }) }))
vi.mock('../../../auth/AccessContext', () => ({ useAccess: () => ({ access: null }) }))

const questions = () => [...document.querySelectorAll('.help-topic summary')].map((one) => one.textContent)
const open = (onClose = () => {}) => render(<MemoryRouter><HelpDrawer onClose={onClose} /></MemoryRouter>)

beforeEach(() => { now.role = 'Admin' })
afterEach(cleanup)

describe('«Kömək»', () => {
  it('answers only about pages the person may open', () => {
    now.role = 'Manager'
    open()
    expect(questions()).toEqual(HELP_TOPICS.filter(({ page }) => canOpen(page, 'Manager', null)).map(({ question }) => question))
  })

  it('finds a question by a word of its answer, and leads to the page', () => {
    const onClose = vi.fn()
    open(onClose)
    expect(questions()).toHaveLength(HELP_TOPICS.length)
    fireEvent.change(screen.getByRole('searchbox'), { target: { value: 'gözləyən tələblər' } })
    expect(questions()).toEqual(['İşçi telefonunu dəyişib'])
    const link = document.querySelector<HTMLAnchorElement>('.help-topic a')!
    expect(link.getAttribute('href')).toBe('/admin/device-changes')
    fireEvent.click(link)
    expect(onClose).toHaveBeenCalledOnce()
  })

  it('takes the focus, closes on Esc and gives the focus back', () => {
    const opener = document.body.appendChild(document.createElement('button'))
    opener.focus()
    const onClose = vi.fn()
    const { unmount } = open(onClose)
    expect(screen.getByRole('dialog').contains(document.activeElement)).toBe(true)
    fireEvent.keyDown(document.activeElement!, { key: 'Escape' })
    expect(onClose).toHaveBeenCalledOnce()
    unmount()
    expect(document.activeElement).toBe(opener)
    opener.remove()
  })

  it('opens a WhatsApp chat with the message already typed', () => {
    open()
    const link = new URL(screen.getByRole<HTMLAnchorElement>('link', { name: 'WhatsApp' }).href)
    expect(link.origin + link.pathname).toBe(`https://wa.me/${SUPPORT_WHATSAPP}`)
    expect(link.searchParams.get('text')).toMatch(/^Salam! QRLog panelində kömək lazımdır\. Kod: \S+$/)
  })
})

describe('the answers', () => {
  it('lead to pages that exist', () => {
    const paths = PANEL_PAGES.map(({ path }) => path)
    expect(HELP_TOPICS.filter(({ page }) => !paths.includes(page))).toEqual([])
  })

  it('name buttons and pages as they are written on the screen', () => {
    const files = import.meta.glob(['../**/*.tsx', '../../../components/*.tsx', '!**/*.test.tsx', '!**/help/**'], { query: '?raw', import: 'default', eager: true })
    const code = Object.values(files).join('\n')
    const names = HELP_TOPICS.flatMap(({ steps }) => steps.flatMap((step) => [...step.matchAll(/«([^»]+)»/g)].map((match) => match[1])))
    expect(names.length).toBeGreaterThan(20)
    expect(names.filter((name) => !code.includes(name))).toEqual([])
  })

  it('give the same number as the operator console', () => {
    const [code] = Object.values(import.meta.glob('../../operator/OperatorLayout.tsx', { query: '?raw', import: 'default', eager: true })) as string[]
    const phone = /SUPPORT = \{[^}]*phone: '([^']+)'/.exec(code)?.[1]
    expect(phone?.replace(/\D/g, '')).toBe(SUPPORT_WHATSAPP)
  })
})
