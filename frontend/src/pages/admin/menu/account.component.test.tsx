// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { AccountMenu } from './AccountMenu'
import { CompanyMark } from './CompanyMark'
import { MenuLogo } from './MenuLogo'

/** The top and the foot of the menu: the product's logo, and the account with help, settings and the way out. */

const now = vi.hoisted(() => ({ logout: vi.fn(), branding: { displayName: 'Dalğa MMC', color: null as string | null, logoUrl: null as string | null } }))
vi.mock('../../../auth/AuthContext', () => ({ useAuth: () => ({ role: 'Admin', email: 'admin@example.com', logout: now.logout }) }))
vi.mock('../../../branding/BrandingContext', () => ({ useBranding: () => now.branding }))

function Address() {
  return <output>{useLocation().pathname}</output>
}
const onHelp = vi.fn()
const show = (isNarrow = false) => render(
  <MemoryRouter initialEntries={['/admin/dashboard']}>
    <Routes><Route path="*" element={<><AccountMenu roleLabel="Şirkət administratoru" isNarrow={isNarrow} onHelp={onHelp} /><Address /></>} /></Routes>
  </MemoryRouter>,
)
const account = () => screen.getByRole('button', { name: /admin@example\.com/ })
const rows = () => [...document.querySelectorAll<HTMLElement>('.nav-flyout button')]

beforeEach(() => { now.logout.mockClear(); onHelp.mockClear() })
afterEach(cleanup)

describe('the account at the foot of the menu', () => {
  it('names the person and the role, and holds settings, help and the way out', () => {
    show()
    expect(account().textContent).toBe('admin@example.comŞirkət administratoru')
    expect(account().firstElementChild!.tagName).toBe('svg') // the three dots stand on the left
    expect(rows()).toEqual([])
    fireEvent.click(account())
    expect(rows().map((row) => row.textContent)).toEqual(['Ayarlar', 'Kömək', 'Çıxış'])
    expect(document.activeElement).toBe(rows()[0])
    expect(now.logout).not.toHaveBeenCalled()
  })

  it('opens the settings, marks itself there, and closes', () => {
    show()
    fireEvent.click(account())
    fireEvent.click(screen.getByText('Ayarlar'))
    expect(screen.getByRole('status').textContent).toBe('/admin/settings')
    expect(rows()).toEqual([])
    expect(account().classList.contains('active')).toBe(true)
  })

  it('opens the help and leaves the focus on the button, where the help gives it back', () => {
    show()
    fireEvent.click(account())
    fireEvent.click(screen.getByText('Kömək'))
    expect(onHelp).toHaveBeenCalledOnce()
    expect(document.activeElement).toBe(account())
  })

  it('signs out only by its own row', () => {
    show()
    fireEvent.click(account())
    fireEvent.click(screen.getByText('Çıxış'))
    expect(now.logout).toHaveBeenCalledOnce()
  })

  it('is walked with the arrows and left with Esc', () => {
    show()
    fireEvent.click(account())
    const [settings, help, out] = rows()
    fireEvent.keyDown(settings, { key: 'ArrowDown' })
    expect(document.activeElement).toBe(help)
    fireEvent.keyDown(help, { key: 'ArrowUp' })
    fireEvent.keyDown(settings, { key: 'ArrowUp' })
    expect(document.activeElement).toBe(out)
    fireEvent.keyDown(out, { key: 'Escape' })
    expect(rows()).toEqual([])
    expect(document.activeElement).toBe(account())
  })

  it('says in the narrow menu whose account it is', () => {
    show(true)
    expect(account().title).toBe('admin@example.com · Şirkət administratoru')
    fireEvent.click(account())
    expect(document.querySelector('.nav-flyout.is-beside')).not.toBeNull()
  })
})

describe('the logos', () => {
  const mark = (branding: Partial<typeof now.branding>) => {
    now.branding = { displayName: 'Dalğa MMC', color: null, logoUrl: null, ...branding }
    return render(<CompanyMark />).container
  }

  it('shows the product’s in the menu, and there no company', () => {
    render(<MemoryRouter><MenuLogo /></MemoryRouter>)
    expect(screen.getByRole('link').textContent).toBe('Davamiyyət sistemi')
    expect(screen.getByRole('img', { name: 'QRLog' })).toBeTruthy()
  })

  it('shows the company’s own beside the title, or its letter', () => {
    expect(mark({ logoUrl: '/logos/dalga.png' }).querySelector('img')?.getAttribute('src')).toBe('/logos/dalga.png')
    expect(mark({ color: '#123456' }).textContent).toBe('D')
  })

  it('does not show the product’s logo a second time', () => {
    expect(mark({ color: '#1E70C8', logoUrl: '/brand/qrlog.svg' }).innerHTML).toBe('')
    expect(mark({}).innerHTML).toBe('')
  })
})
