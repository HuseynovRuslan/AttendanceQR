// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { heldAnswer, OK, type Answer } from './fakeNetwork'
import { VoteCampaignCard } from './VoteCampaignCard'

/** The month's ballot: the card shows the month it names, and «silindi» or «yaradılmayıb» only when it is so. */

const api = vi.hoisted(() => ({
  getVoteCampaign: vi.fn(),
  deleteVoteCampaign: vi.fn(),
  resetVoteCampaignVotes: vi.fn(),
  createVoteCampaign: vi.fn(),
  updateVoteCampaign: vi.fn(),
}))
vi.mock('../../api/vote', () => api)
vi.mock('../../api/positions', () => ({ getPositions: async () => ({ status: 200, data: [] }) }))

const ballot = (id: string, votesCast: number) => OK({
  campaign: {
    id, startsOn: '2026-11-28', endsOn: '2026-11-30', startsAt: '00:00', endsAt: '23:59', minCandidates: 3, minVotesToDecide: 5,
    votesCast, state: 'open', notified: true, excludedPositions: [],
  },
})

const card = (period: string, label: string) => (
  <VoteCampaignCard period={period} label={label} onChanged={() => {}} onCampaign={() => {}} />
)
const click = (el: Element) => act(async () => { fireEvent.click(el) })

beforeEach(() => { vi.spyOn(window, 'confirm').mockReturnValue(true) })
afterEach(() => { cleanup(); vi.restoreAllMocks(); vi.clearAllMocks() })

describe('the month on the card', () => {
  it('keeps the chosen month when the earlier month’s answer comes last', async () => {
    const november = heldAnswer()
    const december = heldAnswer()
    api.getVoteCampaign.mockImplementation((period: string) => (period === '2026-11' ? november.promise : december.promise))
    const { rerender } = render(card('2026-11', 'Noyabr'))
    rerender(card('2026-12', 'Dekabr'))
    await act(async () => { december.release(ballot('dec', 12)) })
    expect(screen.getByText(/indiyədək 12 səs/)).toBeTruthy()

    await act(async () => { november.release(ballot('nov', 77)) })
    expect(screen.queryByText(/indiyədək 77 səs/)).toBeNull()
    expect(screen.getByText(/indiyədək 12 səs/)).toBeTruthy()
  })

  it.each<[string, () => Promise<Answer>]>([
    ['the server refused', () => Promise.resolve({ status: 500, data: null })],
    ['the connection dropped', () => Promise.reject(new TypeError('Failed to fetch'))],
  ])('when %s: does not say there is no ballot, and does not offer to make one', async (_why, answer) => {
    api.getVoteCampaign.mockImplementation(answer)
    render(card('2026-11', 'Noyabr'))
    expect(await screen.findByText('Səsvermə məlumatı yüklənmədi — səhifəni yeniləyin.')).toBeTruthy()
    expect(screen.queryByText(/yaradılmayıb/i)).toBeNull()
    expect(screen.queryByRole('button', { name: 'Səsvermə yarat' })).toBeNull()
  })
})

describe('a ballot that was not deleted', () => {
  it('stays on the card, and the card says so', async () => {
    api.getVoteCampaign.mockResolvedValue(ballot('nov', 77))
    api.deleteVoteCampaign.mockResolvedValue({ status: 500, data: null })
    render(card('2026-11', 'Noyabr'))
    await click(await screen.findByRole('button', { name: 'Sil' }))
    expect(screen.queryByText('Səsvermə silindi')).toBeNull()
    expect(screen.queryByText('Silinmədi')).toBeTruthy()
    expect(screen.getByText(/indiyədək 77 səs/)).toBeTruthy()
  })
})
