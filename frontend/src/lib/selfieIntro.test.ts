import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { countSelfieIntro, INTRO_TIMES, needsSelfieIntro } from './selfieIntro'

beforeEach(() => {
  const store = new Map<string, string>()
  vi.stubGlobal('localStorage', {
    getItem: (k: string) => store.get(k) ?? null,
    setItem: (k: string, v: string) => { store.set(k, v) },
  })
})
afterEach(() => { vi.unstubAllGlobals() })

describe('the selfie intro', () => {
  it('is shown for the first check-ins and then no more', () => {
    for (let i = 0; i < INTRO_TIMES; i++) {
      expect(needsSelfieIntro('e1', false)).toBe(true)
      countSelfieIntro('e1')
    }
    expect(needsSelfieIntro('e1', false)).toBe(false)
  })

  it('comes back after a photo with no face', () => {
    for (let i = 0; i < INTRO_TIMES; i++) countSelfieIntro('e1')
    expect(needsSelfieIntro('e1', true)).toBe(true)
  })

  it('counts each person on a shared phone separately', () => {
    for (let i = 0; i < INTRO_TIMES; i++) countSelfieIntro('e1')
    expect(needsSelfieIntro('e2', false)).toBe(true)
  })

  it('is shown when the phone cannot remember, or does not know who is asking', () => {
    expect(needsSelfieIntro(null, false)).toBe(true)
    vi.stubGlobal('localStorage', {
      getItem: () => { throw new Error('denied') },
      setItem: () => { throw new Error('denied') },
    })
    expect(() => countSelfieIntro('e1')).not.toThrow()
    expect(needsSelfieIntro('e1', false)).toBe(true)
  })
})
