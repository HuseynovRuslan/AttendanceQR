// @vitest-environment jsdom
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { Lang } from './languages'
import { asShown, useLanguage } from './useLanguage'

vi.mock('./dict', () => ({
  dictionary: {
    Bağla: ['Закрыть', 'Close'],
    'işçi seçilib': ['сотр. выбрано', 'employees chosen'],
    Hamısı: ['Все', 'All'],
    '{name} silinsin?': ['Удалить: {name}?', 'Delete {name}?'],
  },
}))

function Page({ lang, count = 1 }: { lang: Lang; count?: number }) {
  useLanguage(lang)
  return (
    <main>
      <button title="Bağla">Bağla</button>
      <p>{count} işçi seçilib</p>
      <select aria-label="Filial">
        <option value="">Hamısı</option>
        <option>Hamısı</option>
      </select>
      <textarea defaultValue="Hamısı" />
    </main>
  )
}
const words = () => document.querySelector('p')!.textContent

afterEach(cleanup)

describe('useLanguage', () => {
  it('shows the panel in the chosen language, with its hints', async () => {
    render(<Page lang="ru" />)
    const button = await screen.findByRole('button', { name: 'Закрыть' })
    expect(button.title).toBe('Закрыть')
    expect(document.documentElement.lang).toBe('ru')
    expect(asShown('Bağla')).toBe('Закрыть')
  })

  it('translates again what React writes later', async () => {
    const { rerender } = render(<Page lang="ru" count={1} />)
    await screen.findByText('Закрыть')
    rerender(<Page lang="ru" count={12} />)
    await waitFor(() => expect(words()).toBe('12 сотр. выбрано'))
  })

  it('leaves what goes to the server: typed text, and an option that has no value of its own', async () => {
    render(<Page lang="ru" />)
    await screen.findByText('Закрыть')
    const [all, own] = document.querySelectorAll('option')
    expect(all.textContent).toBe('Все')
    expect(own.value).toBe('Hamısı')
    expect(document.querySelector('textarea')!.value).toBe('Hamısı')
  })

  it('changes from one language to another and back to Azerbaijani', async () => {
    const { rerender } = render(<Page lang="ru" />)
    await screen.findByText('Закрыть')
    rerender(<Page lang="en" />)
    await screen.findByText('Close')
    rerender(<Page lang="az" />)
    expect(screen.getByRole('button').textContent).toBe('Bağla')
    expect(screen.getByRole('button').title).toBe('Bağla')
    expect(document.documentElement.lang).toBe('az')
  })

  it('prints in Azerbaijani and shows the chosen language again afterwards', async () => {
    render(<Page lang="ru" />)
    await screen.findByText('Закрыть')
    window.dispatchEvent(new Event('beforeprint'))
    expect(words()).toBe('1 işçi seçilib')
    window.dispatchEvent(new Event('afterprint'))
    expect(words()).toBe('1 сотр. выбрано')
  })

  it('asks its questions in the chosen language, and gives the browser its own window back', async () => {
    const ask = vi.fn(() => true)
    window.confirm = ask
    const { unmount } = render(<Page lang="ru" />)
    await screen.findByText('Закрыть')
    window.confirm('Aysel silinsin?')
    expect(ask).toHaveBeenCalledWith('Удалить: Aysel?')
    unmount()
    expect(window.confirm).toBe(ask)
  })
})
