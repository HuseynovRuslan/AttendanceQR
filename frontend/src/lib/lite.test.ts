import { afterEach, describe, expect, it, vi } from 'vitest'
import { isLowEndDevice } from './lite'

/** Which phone is asking: the three things the decision reads, and the override. */
function phone(ua: string, over: { deviceMemory?: number; hardwareConcurrency?: number; forced?: string } = {}) {
  vi.stubGlobal('navigator', { userAgent: ua, deviceMemory: over.deviceMemory, hardwareConcurrency: over.hardwareConcurrency })
  vi.stubGlobal('localStorage', {
    getItem: (key: string) => (key === 'attendanceqr.lite' ? over.forced ?? null : null),
  })
}

const ANDROID = (version: number) =>
  `Mozilla/5.0 (Linux; Android ${version}; SM-A105F) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Mobile Safari/537.36`
const IPHONE = 'Mozilla/5.0 (iPhone; CPU iPhone OS 15_8 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/15.6 Mobile/15E148 Safari/604.1'

afterEach(() => { vi.unstubAllGlobals() })

describe('isLowEndDevice', () => {
  it('takes a 2 GB Android phone for an old one', () => {
    phone(ANDROID(11), { deviceMemory: 2, hardwareConcurrency: 8 })
    expect(isLowEndDevice()).toBe(true)
  })

  it('takes a four-core Android phone for an old one', () => {
    phone(ANDROID(10), { deviceMemory: 4, hardwareConcurrency: 4 })
    expect(isLowEndDevice()).toBe(true)
  })

  it('takes Android 8 for an old phone whatever it reports', () => {
    phone(ANDROID(8), { deviceMemory: 8, hardwareConcurrency: 8 })
    expect(isLowEndDevice()).toBe(true)
  })

  it('leaves a recent Android phone as it is', () => {
    phone(ANDROID(13), { deviceMemory: 8, hardwareConcurrency: 8 })
    expect(isLowEndDevice()).toBe(false)
  })

  it('leaves an Android phone that reports nothing as it is', () => {
    phone(ANDROID(12))
    expect(isLowEndDevice()).toBe(false)
  })

  it('never decides an iPhone is old by its four reported cores', () => {
    phone(IPHONE, { hardwareConcurrency: 4 })
    expect(isLowEndDevice()).toBe(false)
  })

  it('can be switched on or off by hand, either way', () => {
    phone(ANDROID(13), { deviceMemory: 8, hardwareConcurrency: 8, forced: '1' })
    expect(isLowEndDevice()).toBe(true)
    phone(ANDROID(8), { deviceMemory: 1, hardwareConcurrency: 2, forced: '0' })
    expect(isLowEndDevice()).toBe(false)
  })
})
