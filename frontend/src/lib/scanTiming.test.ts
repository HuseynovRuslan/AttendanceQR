import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  readTimingSwitch, timingEnabled, timingHas, timingHistory, timingMark, timingNote, timingReport, timingReset, timingSave,
} from './scanTiming'

beforeEach(() => {
  const store = new Map<string, string>()
  vi.stubGlobal('localStorage', {
    getItem: (k: string) => store.get(k) ?? null,
    setItem: (k: string, v: string) => { store.set(k, v) },
    removeItem: (k: string) => { store.delete(k) },
  })
  vi.useFakeTimers()
  timingReset()
})
afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

describe('ölçmə rejimi', () => {
  it('is off until a phone is told otherwise, and can be told to stop', () => {
    expect(timingEnabled()).toBe(false)
    readTimingSwitch('?timing=1')
    expect(timingEnabled()).toBe(true)
    readTimingSwitch('?foo=bar')
    expect(timingEnabled()).toBe(true)
    readTimingSwitch('?timing=0')
    expect(timingEnabled()).toBe(false)
  })

  it('keeps the first time a step was reached', () => {
    vi.advanceTimersByTime(700)
    timingMark('camera')
    vi.advanceTimersByTime(5_000)
    timingMark('camera')

    expect(timingReport()).toContain('Kamera hazır: 700 ms')
  })

  it('says what it does not know instead of inventing a number', () => {
    expect(timingHas('answer')).toBe(false)
    expect(timingReport()).toContain('Server cavabı: —')
  })

  it('reports a scan step by step, with what was noted about it', () => {
    vi.advanceTimersByTime(600); timingMark('camera')
    vi.advanceTimersByTime(2_000); timingMark('decoded')
    vi.advanceTimersByTime(300); timingMark('send')
    vi.advanceTimersByTime(450); timingMark('answer')
    vi.advanceTimersByTime(50); timingMark('card')
    timingNote('accuracy', 600)
    timingNote('unrefined', true)
    timingNote('earlyCamera', true)
    timingNote('result', 'CheckOut')

    const report = timingReport()
    expect(report).toContain('Kamera hazır: 600 ms (yoxlamalarla birlikdə açıldı)')
    expect(report).toContain('Poster tutulana qədər (insan): 2000 ms')
    expect(report).toContain('Server cavabı: 450 ms')
    expect(report).toContain('Oxundu → nəticə: 800 ms')
    expect(report).toContain('±600 m, içəridə — gözlənilmədi')
    expect(report).toContain('Nəticə: CheckOut')
  })

  it('keeps earlier scans only on a phone where the mode is on', () => {
    timingSave()
    expect(timingHistory()).toEqual([])

    readTimingSwitch('?timing=1')
    timingSave()
    expect(timingHistory()).toHaveLength(1)
  })
})
