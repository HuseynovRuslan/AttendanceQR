// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { useState } from 'react'
import { afterEach, describe, expect, it } from 'vitest'
import { WorkCyclePicker, type WorkCycleValue } from './WorkCyclePicker'

/** «Fərdi…» — a rotation written in numbers: it opens from any ready one, and the two numbers do not move each other. */

afterEach(cleanup)

let value: WorkCycleValue
function Form({ start }: { start: WorkCycleValue }) {
  const [cycle, setCycle] = useState(start)
  value = cycle
  return <WorkCyclePicker value={cycle} onChange={setCycle} />
}

const picker = () => screen.getByRole('combobox') as HTMLSelectElement
/** «Neçə gün iş» and «Neçə gün istirahət». */
const numbers = () => screen.queryAllByRole('spinbutton') as HTMLInputElement[]
const type = (input: HTMLInputElement, text: string) => fireEvent.change(input, { target: { value: text } })

const EVERY_OTHER_DAY: WorkCycleValue = { days: 2, onDays: 1, anchor: '2026-07-01' }
const FIVE_THREE: WorkCycleValue = { days: 8, onDays: 5, anchor: '2026-07-01' }

describe('«Fərdi…»', () => {
  it('opens the two numbers from a ready rotation, and closes them again', () => {
    render(<Form start={EVERY_OTHER_DAY} />)
    expect(numbers()).toHaveLength(0)
    fireEvent.change(picker(), { target: { value: 'custom' } })
    expect(picker().value).toBe('custom')
    expect(numbers().map((n) => n.value)).toEqual(['1', '1'])

    fireEvent.change(picker(), { target: { value: '3' } }) // 2 iş / 2 istirahət
    expect(numbers()).toHaveLength(0)
    expect(value).toMatchObject({ days: 4, onDays: 2 })
  })

  it('leaves the rest days as they are when the work days change', () => {
    render(<Form start={FIVE_THREE} />)
    expect(numbers().map((n) => n.value)).toEqual(['5', '3'])
    type(numbers()[0], '6')
    expect(numbers().map((n) => n.value)).toEqual(['6', '3'])
    expect(value).toMatchObject({ days: 9, onDays: 6 })
  })

  it('stays open while a number typed on the way happens to be a ready rotation', () => {
    render(<Form start={{ days: 3, onDays: 2, anchor: '2026-07-01' }} />)
    type(numbers()[1], '2') // 2 / 2 is a ready one
    expect(numbers().map((n) => n.value)).toEqual(['2', '2'])
    expect(picker().value).toBe('custom')
  })
})
