/** The languages of the panel. Azerbaijani is the one its pages are written in; the others are in dict/. */
export const LANGS = ['az', 'ru', 'en'] as const
export type Lang = (typeof LANGS)[number]

/** Each language in its own words, so that somebody who sees the wrong one finds the way back. */
export const LANG_NAMES: Record<Lang, string> = { az: 'Azərbaycanca', ru: 'Русский', en: 'English' }
