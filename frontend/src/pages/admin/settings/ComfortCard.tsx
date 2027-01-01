import { useState } from 'react'
import { LANGS, LANG_NAMES } from '../lang/languages'
import { THEMES, updatePanelPrefs, useIsDesk, usePanelPrefs, type Theme } from '../panelPrefs'
import { Choice, SettingRow, Toggle } from './parts'

const THEME_NAMES: Record<Theme, string> = { light: 'İşıqlı', dark: 'Tünd', system: 'Cihaz kimi' }

/** Where the two boards keep the columns somebody chose (TodayPage, EmployeesPage). */
const COLUMN_KEYS = ['qrlog.today.cols', 'qrlog.employees.cols']
const VERSION = typeof __BUILD_ID__ === 'string' ? __BUILD_ID__ : 'dev'

function hasOwnColumns(): boolean {
  try {
    return COLUMN_KEYS.some((key) => localStorage.getItem(key) !== null)
  } catch {
    return false
  }
}

/** What this browser remembers about the look of the panel. */
export function ComfortCard() {
  const { narrow, theme, lang } = usePanelPrefs()
  const isDesk = useIsDesk()
  const [isChanged, setIsChanged] = useState(hasOwnColumns)

  function resetColumns() {
    COLUMN_KEYS.forEach((key) => localStorage.removeItem(key))
    setIsChanged(false)
  }

  return (
    <section className="card card-pad" aria-labelledby="set-comfort">
      <h2 className="card-title" id="set-comfort">Panelin görünüşü</h2>
      <Choice title="Dil" hint="Yalnız bu brauzerdə və yalnız paneldə. Çap və Excel azərbaycanca qalır." options={LANGS} names={LANG_NAMES} value={lang} onChange={(next) => updatePanelPrefs({ lang: next })} />
      <Choice title="Rəng" hint="«Cihaz kimi» kompüterin və ya telefonun öz ayarına baxır." options={THEMES} names={THEME_NAMES} value={theme} onChange={(next) => updatePanelPrefs({ theme: next })} />
      {isDesk && (
        <Toggle label="Yığcam menyu" hint="Menyuda yalnız işarələr qalır, səhifəyə daha çox yer olur." checked={narrow} onChange={(isOn) => updatePanelPrefs({ narrow: isOn })} />
      )}
      <SettingRow title="Cədvəl sütunları" hint="«Bugünkü davamiyyət» və «İşçilər» cədvəllərində seçdiyiniz sütunlar yadda qalır.">
        <button type="button" className="btn btn-sm" disabled={!isChanged} onClick={resetColumns}>Sıfırla</button>
      </SettingRow>
      <SettingRow title="Versiya" hint="Dəstəyə yazanda bu kodu göstərin.">
        <span className="set-version">{VERSION}</span>
      </SettingRow>
    </section>
  )
}
