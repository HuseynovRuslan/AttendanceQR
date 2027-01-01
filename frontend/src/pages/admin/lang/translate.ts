import type { Lang } from './languages'
import { translateDates } from './dates'

/** Russian says «1 запись», «3 записи», «7 записей»: one text for each, and the number {n} decides which. */
export type Plural = { one?: string; few?: string; many?: string; other?: string }
export type Text = string | Plural

/** Azerbaijani text → [Russian, English]. A name in braces stands for whatever is in that place: «{n} gün». */
export type Dict = Record<string, readonly [ru: Text, en: Text]>

/** Gives the text in another language. A text it does not know comes back as it was. */
export type Translate = (text: string) => string

/** These names in braces stand for a number, all others for any words. */
const NUMBER_NAMES = /^(n\d*|h|m|min|max|hours|on|off|found|added|removed)$/
const NUMBER = '[\\d.,:%+−–-]+(?:\\s\\d{3})*'
const ANY_WORDS = '.*?'

/** Pictures, arrows and punctuation around the words stay; only what is between them is looked up. */
const EDGES = [
  /^([^\p{L}\p{N}«"(]*)(.*?)([^\p{L}\p{N}»")?!]*)$/su, // «(gec: 18 dəq):» → «(gec: 18 dəq)»
  /^([^\p{L}\p{N}«"]*)(.*?)([^\p{L}\p{N}»"]*)$/su, // and then without its brackets
]
/** Where a text may be taken apart, the clearest border first. */
const CLEAR_BORDERS = [/(\s*\n\s*)/, /(\s·\s)/, /(\s[—–]\s)/]
/** These stand inside ordinary sentences too. */
const WEAK_BORDERS = [/((?<=[.!?])\s)/, /(:\s)/, /(,\s)/]

/** Thousands of names pass through a big table: enough to remember them, not so many that memory fills. */
const REMEMBERED = 6000

/** A text with places in it: «{name} silinsin?». */
interface Sentence {
  key: string
  pattern: RegExp
  names: string[]
}

const letters = (text: string) => text.replace(/\{\w+\}|\P{L}/gu, '').length

function sentencesOf(keys: string[]): Sentence[] {
  return keys
    .filter((key) => key.includes('{'))
    // «{n} gün qalıb» before «{n} gün»: the one with more of its own words is the closer match.
    .sort((a, b) => letters(b) - letters(a))
    .map((key) => {
      const names: string[] = []
      const pattern = key.split(/\{(\w+)\}/).map((piece, i) => {
        if (i % 2 === 0) return piece.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
        names.push(piece)
        return NUMBER_NAMES.test(piece) ? `(${NUMBER})` : `(${ANY_WORDS})`
      }).join('')
      return { key, names, pattern: new RegExp(`^${pattern}$`, 'su') }
    })
}

export function makeTranslate(dictionary: Dict, lang: Exclude<Lang, 'az'>): Translate {
  const texts = new Map(Object.entries(dictionary))
  const sentences = sentencesOf([...texts.keys()])
  const plurals = new Intl.PluralRules(lang)
  const remembered = new Map<string, string>()

  function textOf(key: string, count: number): string {
    const text = texts.get(key)![lang === 'ru' ? 0 : 1]
    if (typeof text === 'string') return text
    return text[plurals.select(count) as keyof Plural] ?? text.other ?? text.many ?? text.few ?? text.one ?? key
  }

  /** «Aysel silinsin?» is the sentence «{name} silinsin?» with a name in it. */
  function asSentence(text: string): string | null {
    for (const { key, pattern, names } of sentences) {
      const match = pattern.exec(text)
      if (!match) continue
      const values: Record<string, string> = {}
      names.forEach((name, i) => { values[name] = look(match[i + 1]) ?? match[i + 1] })
      return textOf(key, Number(values.n?.replace(/\s/g, ''))).replace(/\{(\w+)\}/g, (place, name) => values[name] ?? place)
    }
    return null
  }

  /** «Əliyev Ramin · Bugün gəlməyib»: what is known changes, the name stays. */
  function inParts(text: string): string | null {
    for (const border of [...CLEAR_BORDERS, ...WEAK_BORDERS]) {
      const pieces = text.split(border)
      if (pieces.length < 3) continue
      const isWeak = WEAK_BORDERS.includes(border)
      const shown = pieces.map((piece, i) => (i % 2 ? piece : look(piece)))
      // Somebody's own sentence must not come out half in one language, half in the other. A name begins with a capital.
      if (isWeak && shown.some((one, i) => one === null && /^[^\p{Lu}]*\p{Ll}/u.test(pieces[i]))) continue
      const joined = shown.map((one, i) => one ?? pieces[i]).join('')
      if (joined !== text) return joined
    }
    return null
  }

  function look(text: string): string | null {
    if (texts.has(text)) return textOf(text, NaN)
    for (const edges of EDGES) {
      const [, before, words, after] = edges.exec(text)!
      const shown = words && words !== text ? look(words) : null
      if (shown !== null) return before + shown + after
    }
    return asSentence(text) ?? inParts(text) ?? translateDates(text, lang)
  }

  return (text) => {
    if (!/\p{L}/u.test(text)) return text
    const known = remembered.get(text)
    if (known !== undefined) return known
    const [, before, words, after] = /^(\s*)(.*?)(\s*)$/s.exec(text)!
    const shown = before + (look(words.replace(/[^\S\n]+/g, ' ')) ?? words) + after
    if (remembered.size >= REMEMBERED) remembered.clear()
    remembered.set(text, shown)
    return shown
  }
}
