import { useLayoutEffect, useRef } from 'react'
import type { Lang } from './languages'
import { makeTranslate, type Translate } from './translate'
import { showPageIn } from './showPageIn'

const asItIs: Translate = (text) => text
let current: Translate = asItIs

/** A text as it stands on the screen now: for a search box, where somebody types the words they see. */
export const asShown: Translate = (text) => current(text)

async function loadTranslate(lang: Exclude<Lang, 'az'>): Promise<Translate> {
  const { dictionary } = await import('./dict')
  return makeTranslate(dictionary, lang)
}

/** Shows the panel in the language chosen in «Ayarlar» while the panel is open. The other screens stay Azerbaijani. */
export function useLanguage(lang: Lang) {
  const isFirst = useRef(true)

  useLayoutEffect(() => {
    // When the panel opens, it waits hidden for its words instead of flashing Azerbaijani first (menu.css).
    if (isFirst.current && lang !== 'az') document.body.classList.add('panel-wait')
    isFirst.current = false
    if (lang === 'az') return

    let hasLeft = false
    let putBack = () => {}
    loadTranslate(lang)
      .then((translate) => {
        if (hasLeft) return
        current = translate
        putBack = showPageIn(lang, translate)
      })
      .catch(() => { /* The words did not arrive: the panel works on in Azerbaijani. */ })
      .finally(() => document.body.classList.remove('panel-wait'))

    return () => {
      hasLeft = true
      current = asItIs
      document.body.classList.remove('panel-wait')
      putBack()
    }
  }, [lang])
}
