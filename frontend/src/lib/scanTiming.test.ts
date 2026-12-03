import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  readTimingSwitch, timingEarlier, timingEnabled, timingHas, timingHistory, timingMark, timingNote, timingReport, timingReset, timingSave,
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

  it('does not pass the app\'s own patience off as an answer from the server', () => {
    vi.advanceTimersByTime(3_001); timingMark('device')
    timingNote('deviceLate', true)

    expect(timingReport()).toContain('Cihaz cavabı: 3 saniyə ərzində gəlmədi')
  })

  it('says why there is no camera: the day is finished', () => {
    vi.advanceTimersByTime(800); timingMark('today')
    timingNote('day', 'completed')

    expect(timingReport()).toContain('Bugünkü vəziyyət məlum oldu: 800 ms (gün tamamlanıb, kamera açılmır)')
  })

  it('puts the requests of this scan beside the line they went over', () => {
    vi.advanceTimersByTime(20_000)
    timingReset()
    const at = performance.now()
    vi.stubGlobal('navigator', { userAgent: 'x', connection: { type: 'cellular', effectiveType: '3g', downlink: 1.2, rtt: 450 } })
    vi.spyOn(performance, 'getEntriesByType').mockReturnValue([
      { name: 'http://localhost:5103/api/attendance/me/today', startTime: at - 15_000, duration: 40 },
      { name: 'http://localhost:5103/api/attendance/me/today', startTime: at + 5, duration: 6_200.4 },
      { name: 'http://localhost:5103/api/attendance/me/device?fingerprint=abc', startTime: at + 5, duration: 5_900 },
      { name: 'https://app.example/version.json', startTime: at + 8, duration: 910 },
      { name: 'https://fonts.example/css2?family=Inter', startTime: at + 8, duration: 5_000 },
    ] as unknown as PerformanceEntryList)

    const report = timingReport()
    expect(report).toContain('İnternet: cellular · 3g · 1.2 Mbit/s · rtt 450 ms')
    expect(report).toContain('İnternetin cavabı (version.json): 910 ms')
    expect(report).toContain('API sorğuları (ms): me/today 6200 · me/device 5900')
    expect(report).not.toContain('me/today 40')
    expect(report).not.toContain('abc')
  })

  it('keeps the scan itself in the list when there were many requests, and leaves Home\'s out', () => {
    vi.advanceTimersByTime(20_000)
    timingReset()
    const at = performance.now()
    vi.spyOn(performance, 'getEntriesByType').mockReturnValue([
      { name: 'http://localhost:5103/api/announcements', startTime: at - 600, duration: 59 },
      ...Array.from({ length: 9 }, (_, i) => ({ name: `http://localhost:5103/api/x/r${i}`, startTime: at + i, duration: i })),
      { name: 'http://localhost:5103/api/attendance/scan', startTime: at + 4_000, duration: 70 },
    ] as unknown as PerformanceEntryList)

    const report = timingReport()
    expect(report).toContain('attendance/scan 70')
    expect(report).not.toContain('announcements')
  })

  it('tells a session that is over from a day with no check-in at all', () => {
    timingMark('today')
    timingNote('day', 'again')
    expect(timingReport()).toContain('əvvəlki seans bağlıdır, yeni giriş gözlənir')

    timingReset()
    timingMark('today')
    timingNote('day', 'none')
    expect(timingReport()).toContain('bu gün giriş yoxdur')
  })

  it('shows the last scans beside a screen that was only opened, and not the current one twice', () => {
    readTimingSwitch('?timing=1')
    for (const result of ['first', 'second', 'third']) {
      timingReset()
      timingNote('result', result)
      timingSave()
    }
    // The third scan is the one on screen: what came before it.
    expect(timingEarlier().map((r) => /Nəticə: (.*)/.exec(r)?.[1])).toEqual(['second', 'first'])

    // The screen opened again, nothing scanned: the third one is an earlier scan now.
    timingReset()
    expect(timingEarlier().map((r) => /Nəticə: (.*)/.exec(r)?.[1])).toEqual(['third', 'second'])
  })

  it('keeps earlier scans only on a phone where the mode is on', () => {
    timingSave()
    expect(timingHistory()).toEqual([])

    readTimingSwitch('?timing=1')
    timingSave()
    expect(timingHistory()).toHaveLength(1)
  })
})
