// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ReferenceResetDialog } from './ReferenceResetDialog'

afterEach(cleanup)

const noop = () => {}

function confirmButton() {
  return screen.getByRole('button', { name: /sıfırla/i }) as HTMLButtonElement
}

describe('ReferenceResetDialog', () => {
  it('resets one person only with a reason, and sends it cleaned', () => {
    const onConfirm = vi.fn()
    render(<ReferenceResetDialog name="Aysel" count={1} busy={false} error={null} notice={null} onCancel={noop} onConfirm={onConfirm} />)

    expect(screen.queryByLabelText(/işçi sayını yazın/i)).toBeNull()
    expect(confirmButton().disabled).toBe(true)

    fireEvent.change(screen.getByLabelText('Səbəb'), { target: { value: '  Səhv\n üz ' } })
    expect(confirmButton().disabled).toBe(false)
    fireEvent.click(confirmButton())

    expect(onConfirm).toHaveBeenCalledWith('Səhv üz')
  })

  it('resets everyone only with a reason and the number of people typed back', () => {
    const onConfirm = vi.fn()
    render(<ReferenceResetDialog name={null} count={12} busy={false} error={null} notice={null} onCancel={noop} onConfirm={onConfirm} />)

    expect(screen.getByText(/işçinin referans şəkli sıfırlanacaq/)).toBeTruthy()
    fireEvent.change(screen.getByLabelText('Səbəb'), { target: { value: 'Quraşdırmada admin üzü' } })
    expect(confirmButton().disabled).toBe(true)

    fireEvent.change(screen.getByLabelText(/işçi sayını yazın/i), { target: { value: '11' } })
    expect(confirmButton().disabled).toBe(true)
    fireEvent.change(screen.getByLabelText(/işçi sayını yazın/i), { target: { value: '12' } })
    expect(confirmButton().disabled).toBe(false)

    fireEvent.click(confirmButton())
    expect(onConfirm).toHaveBeenCalledWith('Quraşdırmada admin üzü')
  })

  it('asks again when the server says the number changed', () => {
    const onConfirm = vi.fn()
    const props = { name: null, busy: false, error: null, onCancel: noop, onConfirm }
    const { rerender } = render(<ReferenceResetDialog {...props} count={12} notice={null} />)
    fireEvent.change(screen.getByLabelText('Səbəb'), { target: { value: 'Təmizlik' } })
    fireEvent.change(screen.getByLabelText(/işçi sayını yazın/i), { target: { value: '12' } })

    rerender(<ReferenceResetDialog {...props} count={13} notice="İşçi sayı dəyişib: indi 13 nəfərdir." />)

    expect(screen.getByText(/indi 13 nəfərdir/)).toBeTruthy()
    expect((screen.getByLabelText(/işçi sayını yazın/i) as HTMLInputElement).value).toBe('')
    expect(confirmButton().disabled).toBe(true)
    fireEvent.click(confirmButton())
    expect(onConfirm).not.toHaveBeenCalled()
  })
})
