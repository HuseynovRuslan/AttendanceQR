import { describe, expect, it } from 'vitest'
import { dictionary } from './dict'
import { makeTranslate, type Dict } from './translate'

const small: Dict = {
  Bağla: ['Закрыть', 'Close'],
  Bugün: ['Сегодня', 'Today'],
  gecikdi: ['опоздание', 'late'],
  '{n} qeyd': [{ one: '{n} запись', few: '{n} записи', many: '{n} записей' }, { one: '{n} record', other: '{n} records' }],
  '{name} silinsin?': ['Удалить: {name}?', 'Delete {name}?'],
  '(gec: {n} dəq)': ['(поздно: {n} мин)', '(late: {n} min)'],
}
const ru = makeTranslate(small, 'ru')
const en = makeTranslate(small, 'en')

describe('makeTranslate', () => {
  it('gives the word in the chosen language and keeps the spaces around it', () => {
    expect(ru('Bağla')).toBe('Закрыть')
    expect(en(' Bağla\n')).toBe(' Close\n')
  })

  it('leaves alone what it does not know: names, numbers, somebody’s own words', () => {
    for (const text of ['Aysel Məmmədova', '08:00–18:00', '—', '', 'Avtobus gecikdi, sonra gəldim']) expect(ru(text)).toBe(text)
  })

  it('keeps the signs and the punctuation around the words', () => {
    expect(ru('✓ Bağla:')).toBe('✓ Закрыть:')
    expect(ru('(gec: 18 dəq),')).toBe('(поздно: 18 мин),')
  })

  it('puts the names and numbers of a sentence into the translated one', () => {
    expect(ru('Aysel Məmmədova silinsin?')).toBe('Удалить: Aysel Məmmədova?')
    expect(['1 qeyd', '3 qeyd', '7 qeyd'].map(ru)).toEqual(['1 запись', '3 записи', '7 записей'])
    expect(['1 qeyd', '3 qeyd'].map(en)).toEqual(['1 record', '3 records'])
  })

  it('takes a number only where a number belongs', () => {
    expect(ru('Yeni qeyd')).toBe('Yeni qeyd')
  })

  it('changes the parts it knows and keeps the name beside them', () => {
    expect(ru('Aysel Məmmədova · Bugün')).toBe('Aysel Məmmədova · Сегодня')
  })

  it('writes dates as each language does', () => {
    expect(ru('7 sentyabr 2026, bazar ertəsi')).toBe('7 сентября 2026, понедельник')
    expect(en('7 sentyabr 2026, bazar ertəsi')).toBe('7 September 2026, Monday')
    expect(ru('İyul 2026')).toBe('Июль 2026')
    expect(ru('Mərkəzi bazar')).toBe('Mərkəzi bazar') // a market, not a Sunday
  })
})

describe('the dictionary', () => {
  const entries = Object.entries(dictionary)
  const namesIn = (text: string) => [...new Set(text.match(/\{\w+\}/g) ?? [])].sort()

  it('has every text in both languages, with the same names in braces', () => {
    for (const [az, pair] of entries) for (const text of pair) {
      for (const form of typeof text === 'string' ? [text] : Object.values(text)) {
        expect(form.trim(), az).not.toBe('')
        expect(namesIn(form), az).toEqual(namesIn(az))
      }
    }
  })
})
