// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { logCamera, readCameraLog } from './cameraLog'

/**
 * The camera's own record of what it did. It is read after the fact — by whoever is trying to work
 * out why somebody's camera would not open — so it has to still be there after the screen was closed
 * and opened again, it has to stay small, and writing it must never be the thing that breaks a scan.
 */

beforeEach(() => {
  localStorage.clear()
  vi.spyOn(console, 'info').mockImplementation(() => {})
  vi.spyOn(console, 'warn').mockImplementation(() => {})
})

afterEach(() => {
  vi.restoreAllMocks()
})

describe('the camera log', () => {
  it('keeps what happened, in order, with the time and the details', () => {
    logCamera('init', { attempt: 1 })
    logCamera('timeout', { phase: 'start', ms: 10000 })
    logCamera('ready', { attempt: 2, videoWidth: 640 })

    const ring = readCameraLog()
    expect(ring.map((e) => e.e)).toEqual(['init', 'timeout', 'ready'])
    expect(ring[1]).toMatchObject({ e: 'timeout', phase: 'start', ms: 10000 })
    expect(Number.isNaN(Date.parse(ring[0].t))).toBe(false)
  })

  it('is bounded — one stuck phone cannot fill its own storage', () => {
    for (let i = 0; i < 500; i++) logCamera('init', { attempt: i })

    const ring = readCameraLog()
    expect(ring).toHaveLength(60)
    expect(ring[ring.length - 1].attempt).toBe(499)
  })

  it('puts the failures where they stand out in a console capture', () => {
    logCamera('ready')
    logCamera('error', { kind: 'denied' })
    logCamera('timeout', { phase: 'frames' })
    logCamera('lost', { why: 'ended' })

    expect(console.info).toHaveBeenCalledTimes(1)
    expect(console.warn).toHaveBeenCalledTimes(3)
  })

  it('never throws: no storage, or storage holding something else, loses the ring and nothing more', () => {
    localStorage.setItem('attendanceqr.cameraLog', '{not json')
    expect(readCameraLog()).toEqual([])
    expect(() => logCamera('init')).not.toThrow()

    const setItem = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new DOMException('quota', 'QuotaExceededError')
    })
    expect(() => logCamera('error', { kind: 'unknown' })).not.toThrow()
    setItem.mockRestore()
  })
})
