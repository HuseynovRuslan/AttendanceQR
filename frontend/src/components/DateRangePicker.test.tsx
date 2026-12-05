// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { DateRangePicker } from './DateRangePicker'

/**
 * «Bu ay» and «Keçən ay» on a computer that is not on Baku time (Faza 1.1, review NIT). The month was the machine's
 * own: at 01:00 on 1 December in Baku a machine on UTC still said 30 November, and «Bu ay» was November.
 */
const bakuTz = process.env.TZ

beforeEach(() => {
  process.env.TZ = 'UTC'
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(new Date('2026-11-30T21:00:00Z')) // 01:00 on 1 December in Baku
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
  process.env.TZ = bakuTz
})

function pick(label: string): [string, string] {
  const onApply = vi.fn()
  render(<DateRangePicker from="2026-12-01" to="2026-12-01" onApply={onApply} />)
  fireEvent.click(screen.getByRole('button', { name: /01\.12\.2026/ }))
  fireEvent.click(screen.getByRole('button', { name: label }))
  return onApply.mock.calls[0] as [string, string]
}

describe("the picker's months are the company's", () => {
  it('«Bu ay» is December', () => {
    expect(pick('Bu ay')).toEqual(['2026-12-01', '2026-12-01'])
  })

  it('«Keçən ay» is all of November', () => {
    expect(pick('Keçən ay')).toEqual(['2026-11-01', '2026-11-30'])
  })
})
