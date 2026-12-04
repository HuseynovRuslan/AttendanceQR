// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { afterEach, describe, expect, it, vi } from 'vitest'

/**
 * The login screen for an account that has been switched off (04.12.2026, Liman). The server answers the RIGHT PIN for
 * a switched-off account with 403 «AccountDeactivated»; the screen used to read every refusal as «Nömrə və ya PIN
 * yanlışdır», so the person tried again into the attempt lock and their manager looked for a PIN problem that was not
 * there. A wrong PIN still reads as one.
 */
const answer = vi.hoisted(() => ({ status: 403, data: { error: 'AccountDeactivated' } as unknown }))

vi.mock('../api/auth', async (original) => ({
  ...(await original<typeof import('../api/auth')>()),
  login: async () => answer,
  appLogin: async () => answer,
}))
vi.mock('../auth/AuthContext', () => ({ useAuth: () => ({ saveToken: () => {}, switchProfile: () => {} }) }))

import { ACCOUNT_DEACTIVATED_TEXT, isAccountDeactivated } from '../api/auth'
import { LoginPage } from './LoginPage'

afterEach(() => cleanup())

function signIn() {
  render(
    <MemoryRouter initialEntries={[{ pathname: '/login', state: { identifier: '0501111111' } }]}>
      <Routes>
        <Route path="/login" element={<LoginPage />} />
      </Routes>
    </MemoryRouter>,
  )
  ;['5', '2', '7', '3'].forEach((digit, i) =>
    fireEvent.change(screen.getByLabelText(`PIN ${i + 1}`), { target: { value: digit } }))
  fireEvent.click(screen.getByRole('button', { name: 'Daxil ol' }))
}

describe('signing in to a switched-off account', () => {
  it('says the account is switched off — not «wrong PIN» — when the server says so', async () => {
    Object.assign(answer, { status: 403, data: { error: 'AccountDeactivated' } })
    signIn()

    expect(await screen.findByText(ACCOUNT_DEACTIVATED_TEXT)).toBeTruthy()
    expect(screen.queryByText('Nömrə və ya PIN yanlışdır')).toBeNull()
  })

  it('still says «wrong PIN» for a wrong PIN, whoever the number belongs to', async () => {
    Object.assign(answer, { status: 401, data: { error: 'InvalidCredentials', remaining: 6 } })
    signIn()

    expect(await screen.findByText('Nömrə və ya PIN yanlışdır')).toBeTruthy()
    expect(screen.queryByText(ACCOUNT_DEACTIVATED_TEXT)).toBeNull()
  })
})

describe('recognising the answer', () => {
  it('is the 403 with that error, and nothing else', () => {
    expect(isAccountDeactivated(403, { error: 'AccountDeactivated' })).toBe(true)
    expect(isAccountDeactivated(401, { error: 'AccountDeactivated' })).toBe(false)
    expect(isAccountDeactivated(403, { error: 'Forbidden' })).toBe(false)
    expect(isAccountDeactivated(403, null)).toBe(false)
    expect(isAccountDeactivated(403, 'AccountDeactivated')).toBe(false)
  })
})
