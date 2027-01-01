import { useState } from 'react'
import { updateMenuPrefs, useIsDesk, useMenuPrefs } from '../menu/menuPrefs'
import { SettingRow, Toggle } from './parts'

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
  const { narrow } = useMenuPrefs()
  const isDesk = useIsDesk()
  const [isChanged, setIsChanged] = useState(hasOwnColumns)

  function resetColumns() {
    COLUMN_KEYS.forEach((key) => localStorage.removeItem(key))
    setIsChanged(false)
  }

  return (
    <section className="card card-pad" aria-labelledby="set-comfort">
      <h2 className="card-title" id="set-comfort">Panelin görünüşü</h2>
      {isDesk && (
        <Toggle label="Yığcam menyu" hint="Menyuda yalnız işarələr qalır, səhifəyə daha çox yer olur." checked={narrow} onChange={(isOn) => updateMenuPrefs({ narrow: isOn })} />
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
