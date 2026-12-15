// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * Taking an account off a crew phone (08.12.2026 — no real scan is lost in silence). It used to be one tap, no question:
 * an account whose scans were still waiting on the phone left them unsendable, and thirty days later they expired with no
 * word to anybody. Now the tap asks first — only then — and says how many and why.
 */
const world = vi.hoisted(() => ({
  profiles: [] as { employeeId: string; name: string; token: string; addedAtMs: number }[],
  queue: [] as { clientScanId: string; employeeId?: string }[],
  removed: [] as string[],
  asked: [] as string[],
  answer: true,
}))

vi.mock('../auth/AuthContext', () => ({ useAuth: () => ({ employeeId: 'me', switchProfile: vi.fn() }) }))
vi.mock('../lib/profiles', () => ({
  listProfiles: () => world.profiles.filter((p) => !world.removed.includes(p.employeeId)),
  removeProfile: (id: string) => { world.removed.push(id) },
  clearProfiles: () => { world.removed.push(...world.profiles.map((p) => p.employeeId)) },
}))
vi.mock('../lib/offlineQueue', async (original) => ({
  ...(await original<typeof import('../lib/offlineQueue')>()),
  allScans: async () => world.queue,
}))
vi.mock('../lib/avatar', () => ({ dropAvatar: () => {} }))
vi.mock('../components/Avatar', () => ({ Avatar: ({ name }: { name: string }) => <span>{name[0]}</span> }))

import { ProfilesPage } from './ProfilesPage'

beforeEach(() => {
  Object.assign(world, {
    profiles: [
      { employeeId: 'me', name: 'Briqadir', token: 't0', addedAtMs: 1 },
      { employeeId: 'w1', name: 'Əli Məmmədov', token: 't1', addedAtMs: 2 },
    ],
    queue: [],
    removed: [],
    asked: [],
    answer: true,
  })
  window.confirm = vi.fn((message?: string) => {
    world.asked.push(message ?? '')
    return world.answer
  })
})
afterEach(cleanup)

describe('taking an account off the phone', () => {
  it('with nothing waiting: removed at once, no question', async () => {
    render(<MemoryRouter><ProfilesPage /></MemoryRouter>)
    fireEvent.click(screen.getByRole('button', { name: 'Əli Məmmədov hesabını sil' }))

    await waitFor(() => expect(world.removed).toEqual(['w1']))
    expect(world.asked).toHaveLength(0)
  })

  it('with scans of theirs still on the phone: asks, says how many, and keeps the account on «no»', async () => {
    world.queue = [{ clientScanId: 'a', employeeId: 'w1' }, { clientScanId: 'b', employeeId: 'w1' }, { clientScanId: 'c', employeeId: 'me' }]
    world.answer = false
    render(<MemoryRouter><ProfilesPage /></MemoryRouter>)
    fireEvent.click(screen.getByRole('button', { name: 'Əli Məmmədov hesabını sil' }))

    await waitFor(() => expect(world.asked).toHaveLength(1))
    expect(world.asked[0]).toMatch(/Əli Məmmədov hesabının telefonda 2 göndərilməmiş skanı var/)
    expect(world.asked[0]).toMatch(/30 gündən sonra vaxtı keçir/)
    expect(world.removed).toEqual([])
  })

  it('and removes it on «yes»', async () => {
    world.queue = [{ clientScanId: 'a', employeeId: 'w1' }]
    render(<MemoryRouter><ProfilesPage /></MemoryRouter>)
    fireEvent.click(screen.getByRole('button', { name: 'Əli Məmmədov hesabını sil' }))

    await waitFor(() => expect(world.removed).toEqual(['w1']))
    expect(world.asked).toHaveLength(1)
  })

  it('clearing every account says how many scans would be left unsendable', async () => {
    world.queue = [{ clientScanId: 'a', employeeId: 'w1' }, { clientScanId: 'b', employeeId: 'w1' }]
    world.answer = false
    render(<MemoryRouter><ProfilesPage /></MemoryRouter>)
    fireEvent.click(screen.getByRole('button', { name: /Bütün hesabları sil/ }))

    await waitFor(() => expect(world.asked).toHaveLength(1))
    expect(world.asked[0]).toMatch(/2 göndərilməmiş skanı var/)
    expect(world.removed).toEqual([])
  })
})
