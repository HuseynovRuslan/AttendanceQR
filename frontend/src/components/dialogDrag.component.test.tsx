// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { useCorrectionReason } from './CorrectionReason'
import { PhotoCompareModal } from './PhotoCompareModal'

/**
 * Selecting text in a dialog and letting the mouse go outside its card. The browser reports that as a click on the
 * backdrop, and the dialog used to close with the typed words in it. Only a press that began on the backdrop closes it.
 */

afterEach(() => cleanup())

function selectTextAndLetGoOutside(text: HTMLElement, backdrop: HTMLElement) {
  fireEvent.mouseDown(text)
  fireEvent.mouseUp(backdrop)
  fireEvent.click(backdrop)
}

function pressOutside(backdrop: HTMLElement) {
  fireEvent.mouseDown(backdrop)
  fireEvent.mouseUp(backdrop)
  fireEvent.click(backdrop)
}

function PageWithReason() {
  const { ask, dialog } = useCorrectionReason()
  return <>{dialog}<button onClick={() => void ask({ title: 'Günü bağla' })}>Aç</button></>
}

describe('the reason dialog', () => {
  function open() {
    render(<PageWithReason />)
    fireEvent.click(screen.getByRole('button', { name: 'Aç' }))
    const text = screen.getByRole('textbox') as HTMLTextAreaElement
    fireEvent.change(text, { target: { value: 'Arayış gətirdi' } })
    return { text, backdrop: screen.getByRole('dialog').parentElement! }
  }

  it('keeps the typed reason when the mouse is let go outside', () => {
    const { text, backdrop } = open()
    selectTextAndLetGoOutside(text, backdrop)
    expect((screen.getByRole('textbox') as HTMLTextAreaElement).value).toBe('Arayış gətirdi')
  })

  it('still closes on a press outside', () => {
    const { backdrop } = open()
    pressOutside(backdrop)
    expect(screen.queryByRole('dialog')).toBeNull()
  })
})

describe('the photo comparison', () => {
  function open() {
    const onClose = vi.fn()
    render(
      <PhotoCompareModal
        title="Bir İşçi" referenceUrl={null} checkInUrl={null} checkInTakenAtUtc={null} recordId="r1" canAct onClose={onClose}
      />,
    )
    return { onClose, text: screen.getByLabelText('İşçiyə mesaj'), backdrop: screen.getByText('Bir İşçi').closest('.card')!.parentElement! }
  }

  it('stays when the mouse is let go outside', () => {
    const { onClose, text, backdrop } = open()
    selectTextAndLetGoOutside(text, backdrop)
    expect(onClose).not.toHaveBeenCalled()
  })

  it('still closes on a press outside', () => {
    const { onClose, backdrop } = open()
    pressOutside(backdrop)
    expect(onClose).toHaveBeenCalledTimes(1)
  })
})
