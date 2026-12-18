// @vitest-environment jsdom
// A field worker taps «Ərazidəyəm» and the phone refuses the location. In the iPhone app the card names the app's own
// switch («Ayarlar → QRLog → Məkan»), never a browser. On the web the words stay as they were. Nothing is sent: the
// position is refused before any request.
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const device = vi.hoisted(() => ({ platform: 'web' as 'web' | 'ios' }))
vi.mock('@capacitor/core', async (original) => ({
  ...(await original<typeof import('@capacitor/core')>()),
  Capacitor: { isNativePlatform: () => device.platform !== 'web', getPlatform: () => device.platform },
}))
vi.mock('../lib/geo', () => ({ getPosition: async () => ({ ok: false, kind: 'denied' }) }))
const sent = vi.hoisted(() => ({ calls: 0 }))
vi.mock('../api/fieldVisits', () => ({
  checkInFieldVisit: async () => {
    sent.calls++
    return { status: 200, data: {} }
  },
}))

import type { MyFieldVisit } from '../api/fieldVisits'
import { FieldVisitCards } from './FieldVisitCards'

const VISIT: MyFieldVisit = {
  checklist: [], checklistDone: 0, checklistTotal: 0, hasWorkPhoto: false, id: 'fv-1', status: 'Assigned',
  selfReported: false, assignedByName: 'Rəhbər', targetLabel: 'Obyekt 1', targetLatitude: null, targetLongitude: null,
  targetRadiusMeters: null, checkInAtUtc: null, checkInDistanceMeters: null, checkOutAtUtc: null, note: null,
}

beforeEach(() => {
  device.platform = 'web'
  sent.calls = 0
})
afterEach(() => cleanup())

async function tapArrivedWithLocationRefused(): Promise<string> {
  render(
    <MemoryRouter>
      <FieldVisitCards visits={[VISIT]} onChanged={async () => {}} />
    </MemoryRouter>,
  )
  fireEvent.click(screen.getByRole('button', { name: /Ərazidəyəm/ }))
  return (await screen.findByText(/^GPS icazəsi bağlıdır/)).textContent ?? ''
}

describe('a refused location on a field visit', () => {
  it('in the iPhone app: the app’s own switch, and no browser', async () => {
    device.platform = 'ios'
    const text = await tapArrivedWithLocationRefused()
    expect(text).toBe('GPS icazəsi bağlıdır — Ayarlar → QRLog → Məkan → «Tətbiqdən istifadə edərkən»')
    expect(text).not.toMatch(/[Bb]rauzer|Chrome|Safari/)
    expect(sent.calls).toBe(0)
  })

  it('on the web: word for word as before', async () => {
    const text = await tapArrivedWithLocationRefused()
    expect(text).toBe('GPS icazəsi bağlıdır — brauzer/telefon ayarlarından yeri açın')
    expect(sent.calls).toBe(0)
  })
})
