// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

const device = vi.hoisted(() => ({ platform: 'web' }))
vi.mock('@capacitor/core', () => ({
  Capacitor: { isNativePlatform: () => device.platform !== 'web', getPlatform: () => device.platform },
}))
vi.mock('../api/assistant', () => ({
  sendAssistantChat: vi.fn(async () => ({ status: 200, data: { reply: 'Test cavabı', actions: [] } })),
  transcribeVoice: vi.fn(),
}))

import { sendAssistantChat, transcribeVoice } from '../api/assistant'

const getUserMedia = vi.fn().mockRejectedValue(new Error('Simulated denial'))

beforeEach(() => {
  vi.stubGlobal('navigator', { userAgent: 'iPhone', mediaDevices: { getUserMedia } })
  vi.stubGlobal('MediaRecorder', class {})
  HTMLElement.prototype.scrollIntoView = vi.fn()
})

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  vi.clearAllMocks()
  Reflect.deleteProperty(HTMLElement.prototype, 'scrollIntoView')
})

async function openHelp(platform: string) {
  device.platform = platform
  const { HelpChatPage } = await import('./HelpChatPage')
  render(<MemoryRouter><HelpChatPage /></MemoryRouter>)
}

it('keeps native iOS help text-only even when recording APIs are available', async () => {
  await openHelp('ios')
  expect(screen.queryByRole('button', { name: 'Səslə soruş' })).toBeNull()
  expect(screen.queryByText(/🎤/)).toBeNull()
  fireEvent.change(screen.getByRole('textbox'), { target: { value: 'Test sualı' } })
  fireEvent.click(screen.getByRole('button', { name: 'Göndər' }))
  expect(await screen.findByText('Test cavabı')).toBeTruthy()
  expect(sendAssistantChat).toHaveBeenCalledWith([{ role: 'user', content: 'Test sualı' }])
  expect(getUserMedia).not.toHaveBeenCalled()
  expect(transcribeVoice).not.toHaveBeenCalled()
})

it.each(['web', 'android'])('keeps voice questions available on %s', async platform => {
  await openHelp(platform)
  fireEvent.click(screen.getByRole('button', { name: 'Səslə soruş' }))
  expect(getUserMedia).toHaveBeenCalledWith({ audio: true })
  expect(await screen.findByText(/Mikrofon icazəsi verilmədi/)).toBeTruthy()
})

it('rechecks native iOS at the point of microphone access', async () => {
  await openHelp('web')
  device.platform = 'ios'
  fireEvent.click(screen.getByRole('button', { name: 'Səslə soruş' }))
  expect(getUserMedia).not.toHaveBeenCalled()
})
