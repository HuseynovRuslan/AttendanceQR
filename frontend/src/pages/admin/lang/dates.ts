import type { Lang } from './languages'

/** The names of months and weekdays as lib/format.ts writes them, and the same in Russian and English. */
const MONTHS = {
  az: ['yanvar', 'fevral', 'mart', 'aprel', 'may', 'iyun', 'iyul', 'avqust', 'sentyabr', 'oktyabr', 'noyabr', 'dekabr'],
  ru: ['Январь', 'Февраль', 'Март', 'Апрель', 'Май', 'Июнь', 'Июль', 'Август', 'Сентябрь', 'Октябрь', 'Ноябрь', 'Декабрь'],
  en: ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'],
}
/** After a day Russian changes the ending: «7 сентября». */
const RU_MONTHS_AFTER_DAY = ['января', 'февраля', 'марта', 'апреля', 'мая', 'июня', 'июля', 'августа', 'сентября', 'октября', 'ноября', 'декабря']
const WEEKDAYS = {
  az: ['bazar', 'bazar ertəsi', 'çərşənbə axşamı', 'çərşənbə', 'cümə axşamı', 'cümə', 'şənbə'],
  ru: ['воскресенье', 'понедельник', 'вторник', 'среда', 'четверг', 'пятница', 'суббота'],
  en: ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'],
}

/** The longer name first, or «bazar ertəsi» would be read as «bazar». */
const oneOf = (names: string[]) => [...names].sort((a, b) => b.length - a.length).join('|')

const MONTH = new RegExp(`(?<!\\p{L})(\\d{1,2} )?(${oneOf(MONTHS.az)})(?!\\p{L})`, 'giu')
const WEEKDAY = new RegExp(`(?<!\\p{L})(${oneOf(WEEKDAYS.az)})(?!\\p{L})`, 'giu')

/** «7 sentyabr 2026, bazar ertəsi» → «7 сентября 2026, понедельник». Null when the text is not only a date. */
export function translateDates(text: string, lang: Exclude<Lang, 'az'>): string | null {
  const date = text.replace(/İ/g, 'I') // a pattern that ignores capitals does not take «İ» for «i»
  const isOnlyDate = !/\p{L}/u.test(date.replace(MONTH, '').replace(WEEKDAY, ''))
  if (!isOnlyDate) return null

  const shown = date
    .replace(MONTH, (_, day: string | undefined, name: string) => {
      const names = day && lang === 'ru' ? RU_MONTHS_AFTER_DAY : MONTHS[lang]
      return (day ?? '') + names[MONTHS.az.indexOf(name.toLowerCase())]
    })
    .replace(WEEKDAY, (name: string) => {
      const day = WEEKDAYS[lang][WEEKDAYS.az.indexOf(name.toLowerCase())]
      return /^\p{Lu}/u.test(name) ? day[0].toUpperCase() + day.slice(1) : day
    })
  return shown === date ? null : shown
}
