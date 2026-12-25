// @vitest-environment jsdom
// «PIN-i unutdum» in the iPhone app: the request goes straight to the manager. No camera, no face comparison. The
// website and the Android app keep the face step. No request leaves the test.
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const device = vi.hoisted(() => ({ platform: 'ios' as 'web' | 'android' | 'ios' }))
const api = vi.hoisted(() => ({ forgotPin: vi.fn(), forgotPinCheck: vi.fn(), forgotPinVerify: vi.fn() }))
vi.mock('@capacitor/core', async (original) => ({
  ...(await original<typeof import('@capacitor/core')>()),
  Capacitor: { isNativePlatform: () => device.platform !== 'web', getPlatform: () => device.platform },
}))
vi.mock('../api/auth', async (original) => ({ ...(await original<typeof import('../api/auth')>()), ...api }))

import { ForgotPinPage } from './ForgotPinPage'
import { NETWORK_MESSAGE, SERVER_MESSAGE } from './forgotPinOutcome'

const camera = vi.fn()
const SEND = 'Rəhbərə sorğu göndər'

beforeEach(() => {
  device.platform = 'ios'
  vi.resetAllMocks()
  api.forgotPinCheck.mockResolvedValue({ status: 200, data: { known: true } })
  api.forgotPin.mockResolvedValue({ status: 200, data: { ok: true } })
  camera.mockRejectedValue(new Error('NotAllowedError'))
  Object.defineProperty(navigator, 'mediaDevices', { value: { getUserMedia: camera }, configurable: true })
})
afterEach(() => {
  cleanup()
  Reflect.deleteProperty(navigator, 'mediaDevices')
})

function open(identifier = '0501111111') {
  render(
    <MemoryRouter initialEntries={[{ pathname: '/forgot-pin', state: { identifier } }]}>
      <ForgotPinPage />
    </MemoryRouter>,
  )
}
const tap = (name: string) => fireEvent.click(screen.getByRole('button', { name }))

describe('a forgotten PIN in the iPhone app', () => {
  afterEach(() => {
    expect(camera).not.toHaveBeenCalled()
    expect(api.forgotPinVerify).not.toHaveBeenCalled()
  })

  it('goes to the manager, and the screen speaks of no face', async () => {
    open()
    expect(document.body.textContent).toContain('rəhbərinizə sorğu göndəriləcək')
    expect(document.body.textContent).not.toMatch(/[Üü]z(ünü|ün|ü)|kamera|şəkil/i)
    tap(SEND)
    expect(await screen.findByText('Sorğu göndərildi')).toBeTruthy()
    expect(api.forgotPin.mock.calls).toEqual([['0501111111']])
  })

  it('an unknown number is named as such, and nothing is sent', async () => {
    api.forgotPinCheck.mockResolvedValue({ status: 200, data: { known: false } })
    open()
    tap(SEND)
    expect(await screen.findByText(/Bu nömrə sistemdə yoxdur/)).toBeTruthy()
    expect(api.forgotPin).not.toHaveBeenCalled()
  })

  it('a check that failed does not hold the request back', async () => {
    api.forgotPinCheck.mockRejectedValueOnce(new Error('timeout'))
    open()
    tap(SEND)
    expect(await screen.findByText('Sorğu göndərildi')).toBeTruthy()
    cleanup()
    api.forgotPinCheck.mockResolvedValueOnce({ status: 500, data: null })
    open()
    tap(SEND)
    expect(await screen.findByText('Sorğu göndərildi')).toBeTruthy()
    expect(api.forgotPin).toHaveBeenCalledTimes(2)
  })

  it('a request that failed is not called sent, and can be sent again', async () => {
    api.forgotPin.mockResolvedValueOnce({ status: 500, data: null }).mockRejectedValueOnce(new Error('offline'))
    open()
    tap(SEND)
    expect(await screen.findByText(SERVER_MESSAGE)).toBeTruthy()
    tap(SEND)
    expect(await screen.findByText(NETWORK_MESSAGE)).toBeTruthy()
    expect(screen.queryByText('Sorğu göndərildi')).toBeNull()
    tap(SEND)
    expect(await screen.findByText('Sorğu göndərildi')).toBeTruthy()
  })

  it('an unfinished number asks nothing of the server', () => {
    open('050111')
    tap(SEND)
    expect(api.forgotPinCheck).not.toHaveBeenCalled()
    expect(api.forgotPin).not.toHaveBeenCalled()
  })
})

describe('a forgotten PIN elsewhere', () => {
  it.each(['web', 'android'] as const)('%s: the face step, as before', async (platform) => {
    device.platform = platform
    open()
    expect(document.body.textContent).toContain('sonra üzünüzü təsdiqləyin — yeni PIN dərhal veriləcək.')
    tap('Davam et')
    expect(await screen.findByText('Üzünüzü təsdiqləyin')).toBeTruthy()
    expect(camera).toHaveBeenCalledTimes(1)
    expect(api.forgotPin).not.toHaveBeenCalled()
  })
})
