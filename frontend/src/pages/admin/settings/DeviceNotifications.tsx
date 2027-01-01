import { useCallback, useEffect, useState } from 'react'
import { isStandalone } from '../../../lib/device'
import { isNativeApp } from '../../../lib/host'
import { disablePush, enablePush, isSubscribed, pushPermission, pushSupported, sendTestPush, TEST_PUSH_TRANSIENT } from '../../../lib/push'
import { DEVICE_CHECK_MS, within } from '../../NotificationSettingsPage'
import { SettingRow } from './parts'

type State = 'checking' | 'on' | 'off' | 'unknown' | 'denied' | 'unsupported'

const TEST_WAIT_MS = 15_000

const TITLES: Record<State, string> = {
  checking: 'Yoxlanılır…',
  on: 'Bu cihazda bildirişlər açıqdır',
  off: 'Bu cihazda bildirişlər söndürülüb',
  unknown: 'Vəziyyəti öyrənmək alınmadı',
  denied: 'Bildiriş icazəsi bağlıdır',
  unsupported: 'Bu brauzerdə bildiriş yoxdur',
}

function explain(state: State): string {
  switch (state) {
    case 'checking': return 'Bu cihazın bildiriş icazəsinə və abunəsinə baxılır.'
    case 'on': return 'Elanlar, növbə xatırlatmaları və seçdiyiniz bildirişlər bu cihaza gəlir.'
    case 'off': return 'Açsanız, elanlar, növbə xatırlatmaları və seçdiyiniz bildirişlər bu cihaza gələcək.'
    case 'unknown': return 'Brauzer vaxtında cavab vermədi. Yenidən yoxlayın; alınmasa, səhifəni yeniləyin.'
    case 'denied': return isNativeApp()
      ? 'Telefonun Ayarlar → Tətbiqlər → QRLog → Bildirişlər bölməsində icazəni açın, sonra bura qayıdın.'
      : 'Brauzerin ünvan sətrindəki kilid işarəsinə toxunun → Bildirişlər → İcazə verin. Sonra səhifəni yeniləyin.'
    case 'unsupported': return isStandalone()
      ? 'Bu cihaz push bildirişlərini dəstəkləmir.'
      : 'iPhone-da bildiriş almaq üçün saytı «Ana ekrana əlavə et» ilə quraşdırın və oradan açın.'
  }
}

function firstState(): State {
  if (!pushSupported()) return 'unsupported'
  return pushPermission() === 'denied' ? 'denied' : 'checking'
}

/** Whether this browser itself receives notifications: a permission of the browser, apart from what the person chose to hear about. */
export function DeviceNotifications() {
  const [state, setState] = useState<State>(firstState)
  const [isBusy, setIsBusy] = useState(false)
  const [message, setMessage] = useState('')

  const check = useCallback(async () => {
    setState('checking')
    // A browser that never answers must not leave «Yoxlanılır…» on the screen for good.
    setState(await within<State>(isSubscribed().then((isOn) => (isOn ? 'on' : 'off')), DEVICE_CHECK_MS, 'unknown'))
  }, [])
  useEffect(() => { if (firstState() === 'checking') void check() }, [check])

  /** One request at a time; its answer is the message under the row. */
  async function run(action: () => Promise<string>) {
    setIsBusy(true)
    setMessage('')
    setMessage(await action().catch(() => 'Alınmadı. Bir azdan yenidən cəhd edin.'))
    setIsBusy(false)
  }

  async function turnOn(): Promise<string> {
    const result = await enablePush()
    if (result === 'ok') setState('on')
    if (result === 'denied') setState('denied')
    if (result === 'disabled') return 'Bu serverdə push bildirişləri hələ qoşulmayıb.'
    if (result === 'unsupported') return 'Bu cihaz push bildirişlərini dəstəkləmir.'
    return result === 'failed' ? 'Alınmadı. Bir azdan yenidən cəhd edin.' : ''
  }

  async function turnOff(): Promise<string> {
    await disablePush()
    setState('off')
    return ''
  }

  async function sendTest(): Promise<string> {
    const result = await within(sendTestPush(), TEST_WAIT_MS, null)
    if (result === null) return 'Sınaq bildirişi göndərilmədi. Bir azdan yenidən cəhd edin.'
    if (result.transient) return TEST_PUSH_TRANSIENT
    if (result.reached === 0) return 'Bu cihazın abunəsi tapılmadı — bildirişləri söndürüb yenidən açın.'
    return 'Sınaq bildirişi göndərildi — bir neçə saniyəyə gəlməlidir.'
  }

  return (
    <>
      <SettingRow title={<span aria-live="polite">{TITLES[state]}</span>} hint={explain(state)}>
        {state === 'on' && <button type="button" className="btn btn-sm" disabled={isBusy} onClick={() => void run(sendTest)}>Sınaq bildirişi</button>}
        {state === 'on' && <button type="button" className="btn btn-sm" disabled={isBusy} onClick={() => void run(turnOff)}>Söndür</button>}
        {state === 'off' && <button type="button" className="btn btn-sm btn-primary" disabled={isBusy} onClick={() => void run(turnOn)}>Bildirişləri aç</button>}
        {state === 'denied' && <button type="button" className="btn btn-sm" disabled={isBusy} onClick={() => void run(turnOn)}>Yenidən yoxla</button>}
        {state === 'unknown' && <button type="button" className="btn btn-sm" onClick={() => void check()}>Yenidən yoxla</button>}
      </SettingRow>
      <p role="status" className="set-done">{message}</p>
    </>
  )
}
