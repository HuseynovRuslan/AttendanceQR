// @vitest-environment jsdom
// «Üz müqayisəsi» — the question the iPhone app puts before the first selfie, and the same text in the profile. What
// matters: it is put only to somebody the server says has not answered; no camera screen exists behind it; it is sent as
// the person who answered; and it never costs anybody a check-in, whatever the connection does.
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const world = vi.hoisted(() => ({
  platform: 'ios' as 'web' | 'ios' | 'android',
  employeeId: 'anar' as string | null,
  calls: [] as { path: string; body?: unknown; asOwner?: string }[],
  /** The server's answer to the POST; a rejection is a phone with no line, a promise that never settles a hung one. */
  post: (async () => ({ status: 200, data: {} })) as () => Promise<{ status: number; data: unknown }>,
  profile: { status: 200, data: {} as unknown },
}))
vi.mock('@capacitor/core', async (original) => ({
  ...(await original<typeof import('@capacitor/core')>()),
  Capacitor: { isNativePlatform: () => world.platform !== 'web', getPlatform: () => world.platform },
}))
vi.mock('../auth/AuthContext', () => ({
  useAuth: () => ({ employeeId: world.employeeId, role: 'Employee', profiles: [], logout: () => {} }),
}))
vi.mock('../api/client', async (original) => ({
  ...(await original<typeof import('../api/client')>()),
  activeEmployeeId: () => world.employeeId,
  apiRequest: (path: string, options: { method?: string; body?: unknown; asOwner?: string } = {}) => {
    world.calls.push({ path, body: options.body, asOwner: options.asOwner })
    return options.method === 'POST' ? world.post() : Promise.resolve(world.profile)
  },
}))

import { getMyProfile } from '../api/attendance'
import { FACE_CONSENT_TEXT, rememberFaceConsent, shouldAskFaceConsent, type FaceConsentFacts } from '../lib/faceConsent'
import { FaceConsentPage } from '../pages/FaceConsentPage'
import { MenuPage } from '../pages/MenuPage'
import { FaceConsentGate } from './FaceConsentGate'

const NONE: FaceConsentFacts = { faceConsent: 'none', faceConsentText: FACE_CONSENT_TEXT, photoRequired: true }

const mounted = vi.fn()
function Scanner() {
  mounted()
  return <p>scanner</p>
}
const openScan = () => render(<MemoryRouter><FaceConsentGate><Scanner /></FaceConsentGate></MemoryRouter>)
const press = async (name: string) => {
  await act(async () => { fireEvent.click(screen.getByRole('button', { name })) })
}

beforeEach(() => {
  Object.assign(world, {
    platform: 'ios', employeeId: 'anar', calls: [], post: async () => ({ status: 200, data: {} }),
    profile: { status: 200, data: { fullName: 'Anar', ...NONE } },
  })
  mounted.mockClear()
  localStorage.clear()
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
  vi.restoreAllMocks()
})

describe('whether to ask', () => {
  const cases: [string, FaceConsentFacts, boolean][] = [
    ['not answered', NONE, true],
    ['agreed', { ...NONE, faceConsent: 'agreed' }, false],
    ['refused', { ...NONE, faceConsent: 'refused' }, false],
    ['no selfie is asked of this person', { ...NONE, photoRequired: false }, false],
    ['the server wants another text than ours', { ...NONE, faceConsentText: FACE_CONSENT_TEXT + 1 }, false],
    ['an older server, which does not know the question', { photoRequired: true }, false],
  ]
  it.each(cases)('%s', (_, me, ask) => {
    rememberFaceConsent('anar', me)
    expect(shouldAskFaceConsent('anar')).toBe(ask)
  })

  it('only in the iPhone app', () => {
    rememberFaceConsent('anar', NONE)
    for (const platform of ['web', 'android'] as const) {
      world.platform = platform
      expect(shouldAskFaceConsent('anar')).toBe(false)
    }
  })

  it('not of a phone that has not heard, nor with no connection, nor when storage is blocked', () => {
    expect(shouldAskFaceConsent('anar')).toBe(false)
    expect(shouldAskFaceConsent(null)).toBe(false)
    rememberFaceConsent('anar', NONE)
    vi.spyOn(navigator, 'onLine', 'get').mockReturnValue(false)
    expect(shouldAskFaceConsent('anar')).toBe(false)
    vi.restoreAllMocks()
    const blocked = { getItem: () => { throw new Error('blocked') }, setItem: () => { throw new Error('blocked') } }
    expect(() => rememberFaceConsent('anar', NONE, blocked)).not.toThrow()
    expect(shouldAskFaceConsent('anar', blocked)).toBe(false)
  })

  it('on a shared phone each account has its own answer, and a profile is kept under the person it was asked for', async () => {
    rememberFaceConsent('anar', { ...NONE, faceConsent: 'agreed' })
    await getMyProfile(undefined, { asOwner: 'leyla' })
    expect(shouldAskFaceConsent('leyla')).toBe(true)
    expect(shouldAskFaceConsent('anar')).toBe(false)
    await getMyProfile('a-saved-accounts-token')     // the account switcher's look at somebody else
    expect(shouldAskFaceConsent('anar')).toBe(false)
  })
})

describe('before the first selfie', () => {
  beforeEach(() => rememberFaceConsent('anar', NONE))

  it('says who gets the photo and what a refusal means, with two answers that look the same', () => {
    openScan()
    const text = document.body.textContent ?? ''
    expect(text).toContain('Amazon Rekognition')
    expect(text).toContain('hər iki şəkil Amazon-un serverinə göndərilir')
    expect(text).toContain('Cloudflare R2')
    expect(text).toContain('Razı olmasanız: girişiniz yenə yazılır')
    expect(text).toContain('QRLog operatoru da şəkli aça bilər')
    const [yes, no] = ['Razıyam', 'Razı deyiləm'].map((name) => screen.getByRole('button', { name }))
    expect(no.className).toBe(yes.className)
    expect(no.parentElement).toBe(yes.parentElement)      // side by side: neither is ever on the screen without the other
    expect(mounted).not.toHaveBeenCalled()
  })

  it.each([['Razıyam', true], ['Razı deyiləm', false]])('%s: sent as this person, the scan opens, and it is not asked again', async (name, agree) => {
    openScan()
    await press(name)
    expect(world.calls).toEqual([
      { path: '/api/attendance/me/face-consent', body: { agree, textVersion: FACE_CONSENT_TEXT }, asOwner: 'anar' },
    ])
    expect(screen.getByText('scanner')).toBeTruthy()
    cleanup()
    openScan()
    expect(screen.getByText('scanner')).toBeTruthy()
  })

  it.each([
    ['no line', () => Promise.reject(new TypeError('offline'))],
    ['the server failed', async () => ({ status: 500, data: {} })],
  ])('%s: the scan opens all the same, and the question comes back next time', async (_, post) => {
    world.post = post
    openScan()
    await press('Razıyam')
    expect(screen.getByText('scanner')).toBeTruthy()
    cleanup()
    openScan()
    expect(screen.queryByText('scanner')).toBeNull()
  })

  it('a server that never answers holds the person for six seconds, not longer', async () => {
    vi.useFakeTimers()
    world.post = () => new Promise(() => {})
    openScan()
    await press('Razı deyiləm')
    expect(screen.queryByText('scanner')).toBeNull()
    expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Razıyam' }).disabled).toBe(true)
    await act(async () => { await vi.advanceTimersByTimeAsync(6000) })
    expect(screen.getByText('scanner')).toBeTruthy()
  })
})

it('after a sign-in: the profile the app reads then is what makes the first scan ask', async () => {
  await act(async () => { await getMyProfile() })       // AuthContext.saveToken
  openScan()
  expect(screen.getByRole('button', { name: 'Razı deyiləm' })).toBeTruthy()
  expect(mounted).not.toHaveBeenCalled()
})

it('a profile that arrives while the scan is open never takes the scan away', async () => {
  const { rerender } = openScan()
  expect(screen.getByText('scanner')).toBeTruthy()
  await act(async () => { await getMyProfile(undefined, { asOwner: 'anar' }) })
  expect(shouldAskFaceConsent('anar')).toBe(true)
  rerender(<MemoryRouter><FaceConsentGate><Scanner /></FaceConsentGate></MemoryRouter>)
  expect(screen.getByText('scanner')).toBeTruthy()
})

describe('in the profile', () => {
  const openPage = async () => {
    await act(async () => { render(<MemoryRouter><FaceConsentPage /></MemoryRouter>) })
  }

  it('shows the answer the server has, and changes it', async () => {
    world.profile = { status: 200, data: { fullName: 'Anar', ...NONE, faceConsent: 'agreed' } }
    await openPage()
    expect(screen.getByRole('status').textContent).toContain('Razısınız')
    await press('Razı deyiləm')
    expect(world.calls[world.calls.length - 1]).toEqual(
      { path: '/api/attendance/me/face-consent', body: { agree: false, textVersion: FACE_CONSENT_TEXT }, asOwner: 'anar' })
    expect(screen.getByRole('status').textContent).toContain('Yadda saxlanıldı. Razı deyilsiniz')
  })

  it('a change that was not saved is said, and the old answer stays on the screen', async () => {
    world.profile = { status: 200, data: { fullName: 'Anar', ...NONE, faceConsent: 'agreed' } }
    world.post = async () => ({ status: 500, data: {} })
    await openPage()
    await press('Razı deyiləm')
    expect(screen.getByRole('alert').textContent).toContain('Yadda saxlanılmadı')
    expect(screen.getByRole('status').textContent).toContain('Razısınız')
  })

  it('an answer that could not be read is not guessed', async () => {
    world.profile = { status: 500, data: {} }
    await openPage()
    expect(screen.getByRole('alert').textContent).toContain('Cavabınız oxunmadı')
    expect(screen.queryByRole('button', { name: 'Razıyam' })).toBeNull()
    world.profile = { status: 200, data: { fullName: 'Anar', ...NONE } }
    await press('Yenidən yoxla')
    expect(screen.getByRole('status').textContent).toContain('Hələ cavab verməmisiniz')
  })

  it.each([
    ['ios', 'none', true, 'Üz müqayisəsi — cavab yoxdur'],
    ['ios', 'refused', true, 'Üz müqayisəsi — razı deyilsiniz'],
    ['ios', 'none', false, null],            // no selfie is asked of them: nothing to answer
    ['web', 'agreed', true, 'Üz müqayisəsi — razısınız'],
    ['web', 'none', true, null],             // nobody on the web has been asked anything
    ['web', undefined, true, null],          // an older server
  ] as const)('the row in the menu: %s, %s, selfie %s', async (platform, faceConsent, photoRequired, label) => {
    world.platform = platform
    world.profile = { status: 200, data: { fullName: 'Anar', ...NONE, faceConsent, photoRequired } }
    await act(async () => { render(<MemoryRouter><MenuPage /></MemoryRouter>) })
    expect(screen.getByText('Anar')).toBeTruthy()
    const row = screen.queryByText(/^Üz müqayisəsi/)
    expect(row?.textContent ?? null).toBe(label)
    if (label) expect(row?.closest('a')?.getAttribute('href')).toBe('/menu/face-consent')
  })
})
