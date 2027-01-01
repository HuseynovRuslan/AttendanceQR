// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { EquipmentPage } from './EquipmentPage'
import { net, OK, resetNetwork, type Answer } from './fakeNetwork'

/** The equipment register: «boşdur» is said only of a register that came and is empty — an import on top of it is a real step. */

vi.mock('../../api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../api/client')>()),
  apiRequest: (await import('./fakeNetwork')).fakeApiRequest,
}))

afterEach(() => { cleanup(); resetNetwork() })

const EMPTY = /Siyahı boşdur/

function renderPage(register: Answer | 'drop') {
  net.routes['GET /api/admin/equipment'] = register
  render(<MemoryRouter><EquipmentPage /></MemoryRouter>)
}

describe('a register that did not come', () => {
  it.each<[string, Answer | 'drop']>([
    ['the server refused', { status: 500, data: null }],
    ['the connection dropped', 'drop'],
  ])('%s: says that, and not that it is empty', async (_why, answer) => {
    renderPage(answer)
    expect(await screen.findByText('Siyahı yüklənmədi — səhifəni yeniləyin.')).toBeTruthy()
    expect(screen.queryByText(EMPTY)).toBeNull()
  })

  it('an empty register still reads as empty', async () => {
    renderPage(OK([]))
    expect(await screen.findByText(EMPTY)).toBeTruthy()
  })
})

describe('a dropped connection while saving', () => {
  it('says so, and the form can be used again', async () => {
    renderPage(OK([{
      id: 'q1', rowNo: 1, fullName: 'Əliyev Zaur', position: null, area: null, equipment: null, systemUnit: null, monitor: null,
      otherEquipment: null, employeeId: null, updatedAtUtc: '2026-12-01T00:00:00Z',
    }]))
    vi.stubGlobal('scrollTo', vi.fn())
    net.routes['PUT /api/admin/equipment/q1'] = 'drop'
    const card = await screen.findByText('Əliyev Zaur')
    await act(async () => { fireEvent.click(card) })
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Redaktə' })) })
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /Yadda saxla/ })) })
    vi.unstubAllGlobals()
    expect(screen.queryByText('Yadda saxlanmadı')).toBeTruthy()
    expect((screen.getByRole('button', { name: /Yadda saxla/ }) as HTMLButtonElement).disabled).toBe(false)
  })
})
