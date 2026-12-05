// @vitest-environment jsdom
import { act, cleanup, render } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * The silent reload into a new build, and a scan still under way (Faza 1.1 review, NIT 3).
 *
 * «Bağla» does not cancel a scan past its poster (owner's decision, 04.12.2026): it goes on in the background, its selfie
 * and position only in memory until it is answered or kept on the phone. The AutoUpdater skipped /scan, but on /home —
 * where «Bağla» leads — it reloaded the moment a new build was published, and the scan was cut off unsaved.
 */
const world = vi.hoisted(() => ({ build: null as string | null }))
vi.mock('./lib/useAppUpdate', () => ({ useAppUpdate: () => world.build }))

import { AutoUpdater } from './App'
import { holdReloads, setReloadForTests } from './lib/chunkLoad'

let reloads = 0
const settle = () => act(async () => { await Promise.resolve() })

beforeEach(() => {
  sessionStorage.clear()
  reloads = 0
  setReloadForTests(() => { reloads++ })
  world.build = 'build-2'
})
afterEach(() => {
  cleanup()
  setReloadForTests(null)
})

describe('a new build published while a scan goes on in the background', () => {
  it('waits for the scan, then reloads — once', async () => {
    const release = holdReloads()
    render(<MemoryRouter initialEntries={['/home']}><AutoUpdater /></MemoryRouter>)
    await settle()

    // Nothing decided yet: the reload's once-per-build mark is not even taken.
    expect(sessionStorage.getItem('attendanceqr.reloadedFor')).toBeNull()
    expect(reloads).toBe(0)

    await act(async () => { release() })
    await settle()

    expect(sessionStorage.getItem('attendanceqr.reloadedFor')).toBe('build-2')
    expect(reloads).toBe(1)
  })

  it('with no scan under way it reloads at once, as it always did — the control', async () => {
    render(<MemoryRouter initialEntries={['/home']}><AutoUpdater /></MemoryRouter>)
    await settle()

    expect(sessionStorage.getItem('attendanceqr.reloadedFor')).toBe('build-2')
  })
})
