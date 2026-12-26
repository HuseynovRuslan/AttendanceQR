// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * The operator console's sign-in and the break-glass «keçid kodu» (B1.1). The way to type a code appears only after the
 * server has said «too many attempts»; the code goes with the PIN; a code that opens nothing reads as one Azerbaijani
 * sentence, whatever the reason.
 */
const calls = vi.hoisted(() => [] as unknown[][])
const answers = vi.hoisted(() => [] as { status: number; data: unknown }[])

vi.mock('../../api/auth', async (original) => ({
  ...(await original<typeof import('../../api/auth')>()),
  operatorLogin: async (...args: unknown[]) => {
    calls.push(args)
    return answers.shift() ?? { status: 401, data: { error: 'InvalidCredentials', remaining: 5 } }
  },
}))
const saved = vi.hoisted(() => [] as string[])
vi.mock('../../auth/AuthContext', () => ({ useAuth: () => ({ saveToken: (t: string) => saved.push(t) }) }))

import { BYPASS_CODE_INVALID_TEXT } from '../../api/auth'
import { OperatorLoginPage } from './OperatorLoginPage'

beforeEach(() => {
  calls.length = 0
  answers.length = 0
  saved.length = 0
})
afterEach(() => cleanup())

function open() {
  render(
    <MemoryRouter initialEntries={['/']}>
      <Routes>
        <Route path="/" element={<OperatorLoginPage />} />
      </Routes>
    </MemoryRouter>,
  )
  fireEvent.change(screen.getByLabelText('Email və ya telefon nömrəsi'), { target: { value: '+994501112233' } })
  ;['4', '8', '3', '9'].forEach((digit, i) =>
    fireEvent.change(screen.getByLabelText(`PIN ${i + 1}`), { target: { value: digit } }))
}

async function submit(expectText: string) {
  fireEvent.click(screen.getByRole('button', { name: 'Daxil ol' }))
  return screen.findByText(expectText)
}

describe('the break-glass code on the operator sign-in', () => {
  it('is not offered until the server says the account is locked', async () => {
    answers.push({ status: 401, data: { error: 'InvalidCredentials', remaining: 6 } })
    open()
    expect(screen.queryByText('Keçid kodunuz var?')).toBeNull()

    await submit('Giriş məlumatları yanlışdır və ya bu hesabın operator icazəsi yoxdur')
    expect(screen.queryByText('Keçid kodunuz var?')).toBeNull()
    expect(screen.queryByLabelText('Keçid kodu')).toBeNull()

    answers.push({ status: 429, data: { error: 'TooManyAttempts', minutes: 1380 } })
    await submit('Çox sayda cəhd — 23 saat sonra yenidən cəhd edin')
    expect(screen.getByText('Keçid kodunuz var?')).toBeTruthy()
    expect(screen.queryByLabelText('Keçid kodu')).toBeNull()   // offered, not opened
  })

  it('sends the code with the PIN once the field is opened and filled', async () => {
    answers.push({ status: 429, data: { error: 'TooManyAttempts', minutes: 5 } })
    open()
    await submit('Çox sayda cəhd — 5 dəqiqə sonra yenidən cəhd edin')
    expect(calls[0]).toEqual(['+994501112233', '4839', undefined])

    fireEvent.click(screen.getByText('Keçid kodunuz var?'))
    fireEvent.change(screen.getByLabelText('Keçid kodu'), { target: { value: ' abcd-efgh-jklm ' } })
    answers.push({ status: 200, data: { token: 'operator-token', employeeId: 'x' } })
    fireEvent.click(screen.getByRole('button', { name: 'Daxil ol' }))

    await vi.waitFor(() => expect(saved).toEqual(['operator-token']))
    expect(calls[1]).toEqual(['+994501112233', '4839', 'abcd-efgh-jklm'])
  })

  it('an opened but empty field sends no code', async () => {
    answers.push({ status: 429, data: { error: 'TooManyAttempts', minutes: 5 } })
    open()
    await submit('Çox sayda cəhd — 5 dəqiqə sonra yenidən cəhd edin')
    fireEvent.click(screen.getByText('Keçid kodunuz var?'))
    answers.push({ status: 429, data: { error: 'TooManyAttempts', minutes: 4 } })
    await submit('Çox sayda cəhd — 4 dəqiqə sonra yenidən cəhd edin')
    expect(calls[1]).toEqual(['+994501112233', '4839', undefined])
  })

  it('says a code that opens nothing in one sentence', async () => {
    answers.push({ status: 429, data: { error: 'TooManyAttempts', minutes: 5 } })
    open()
    await submit('Çox sayda cəhd — 5 dəqiqə sonra yenidən cəhd edin')
    fireEvent.click(screen.getByText('Keçid kodunuz var?'))
    fireEvent.change(screen.getByLabelText('Keçid kodu'), { target: { value: 'ZZZZ-ZZZZ-ZZZZ' } })

    answers.push({ status: 401, data: { error: 'BypassCodeInvalid' } })
    expect(await submit(BYPASS_CODE_INVALID_TEXT)).toBeTruthy()
    expect(BYPASS_CODE_INVALID_TEXT).toBe('Keçid kodu yanlışdır və ya vaxtı bitib')
  })

  it('tells a wrong PIN with a code how many tries the code has left, and when it has none', async () => {
    answers.push({ status: 429, data: { error: 'TooManyAttempts', minutes: 5 } })
    open()
    await submit('Çox sayda cəhd — 5 dəqiqə sonra yenidən cəhd edin')
    fireEvent.click(screen.getByText('Keçid kodunuz var?'))
    fireEvent.change(screen.getByLabelText('Keçid kodu'), { target: { value: 'ABCD-EFGH-JKLM' } })

    answers.push({ status: 401, data: { error: 'InvalidCredentials', remaining: 2 } })
    expect(await submit('PIN yanlışdır — 2 cəhd qalıb')).toBeTruthy()

    answers.push({ status: 401, data: { error: 'InvalidCredentials', remaining: 0 } })
    expect(await submit('PIN yanlışdır. Bu keçid kodu artıq işləmir — yeni kod lazımdır')).toBeTruthy()
  })
})
