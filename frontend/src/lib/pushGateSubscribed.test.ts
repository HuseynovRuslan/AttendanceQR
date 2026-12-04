// @vitest-environment jsdom
import { beforeEach, describe, expect, it } from 'vitest'
import { knownSubscribed, shouldShowPushGate } from './push'

/**
 * The notification gate and somebody already subscribed (audit 03.12.2026, P2-2).
 *
 * The gate closes itself at once for a subscriber — and in doing so never counted as shown, so «the gate may appear
 * today» stayed true for good. The scan screen reads exactly that in its first moment to decide whether to open the
 * camera early, and for every subscriber it never did. What the last subscription check found is now remembered.
 */
beforeEach(() => {
  localStorage.clear()
})

describe('the notification gate', () => {
  it('may appear for somebody never asked', () => {
    expect(knownSubscribed()).toBe(false)
    expect(shouldShowPushGate()).toBe(true)
  })

  it('is not coming for somebody the last check found subscribed', () => {
    localStorage.setItem('attendanceqr.pushSubscribed', '1')

    expect(knownSubscribed()).toBe(true)
    expect(shouldShowPushGate()).toBe(false)
  })

  it('may appear again once the subscription is found gone', () => {
    localStorage.setItem('attendanceqr.pushSubscribed', '1')
    localStorage.removeItem('attendanceqr.pushSubscribed')

    expect(shouldShowPushGate()).toBe(true)
  })
})
