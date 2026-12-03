import { afterEach, describe, expect, it, vi } from 'vitest'
import { androidFacts, applyLiteMode, isLowEndDevice } from './lite'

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

/** What every Android phone's Chrome says since 2023, whichever Android it is. */
const REDUCED = 'Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/125.0.0.0 Mobile Safari/537.36'

function hiding(told: { platformVersion?: string; model?: string } | Error, over: { platform?: string; forced?: string } = {}) {
  const add = vi.fn()
  vi.stubGlobal('navigator', {
    userAgent: REDUCED, deviceMemory: 4, hardwareConcurrency: 8,
    userAgentData: {
      platform: over.platform ?? 'Android',
      getHighEntropyValues: () => (told instanceof Error ? Promise.reject(told) : Promise.resolve(told)),
    },
  })
  vi.stubGlobal('localStorage', { getItem: (key: string) => (key === 'attendanceqr.lite' ? over.forced ?? null : null) })
  vi.stubGlobal('document', { documentElement: { classList: { add } } })
  return add
}

describe('androidFacts', () => {
  it('reads the version and the model that the user agent no longer carries', async () => {
    hiding({ platformVersion: '8.1.0', model: 'SM-J415F' })
    expect(await androidFacts()).toEqual({ version: 8, model: 'SM-J415F' })
  })

  it('knows nothing where there is nobody to ask, or the answer is a refusal', async () => {
    phone(ANDROID(9))
    expect(await androidFacts()).toEqual({ version: null, model: null })
    hiding(new Error('NotAllowedError'))
    expect(await androidFacts()).toEqual({ version: null, model: null })
    hiding({ platformVersion: '15.0.0' }, { platform: 'Windows' })
    expect(await androidFacts()).toEqual({ version: null, model: null })
  })
})

describe('applyLiteMode', () => {
  it('finds the Android 7 phone behind «Android 10; K»', async () => {
    const add = hiding({ platformVersion: '7.0.0', model: 'SM-G570F' })
    applyLiteMode()
    expect(add).not.toHaveBeenCalled()
    await vi.waitFor(() => expect(add).toHaveBeenCalledWith('lite'))
  })

  it('leaves a recent phone as it is', async () => {
    const add = hiding({ platformVersion: '14.0.0', model: 'SM-S918B' })
    applyLiteMode()
    await new Promise((resolve) => setTimeout(resolve, 10))
    expect(add).not.toHaveBeenCalled()
  })

  it('does not overrule a «0» set by hand', async () => {
    const add = hiding({ platformVersion: '7.0.0' }, { forced: '0' })
    applyLiteMode()
    await new Promise((resolve) => setTimeout(resolve, 10))
    expect(add).not.toHaveBeenCalled()
  })
})
