// @vitest-environment jsdom
// What an iPhone app user reads on the help and notice screens: the app's own settings («Ayarlar → QRLog»), never
// Chrome, Safari, an address bar or a private tab. The same screens on the web stay word for word as they were.
import { cleanup, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const device = vi.hoisted(() => ({ platform: 'web' as 'web' | 'android' | 'ios' }))
vi.mock('@capacitor/core', async (original) => ({
  ...(await original<typeof import('@capacitor/core')>()),
  Capacitor: { isNativePlatform: () => device.platform !== 'web', getPlatform: () => device.platform },
}))
vi.mock('../api/attendance', async (original) => ({
  ...(await original<typeof import('../api/attendance')>()),
  getMyProfile: async () => ({ status: 200, data: { fullName: 'Test', consentRequired: true } }),
}))

import { CameraHelp } from '../components/CameraHelp'
import { ConsentGate } from '../components/ConsentGate'
import { GpsHelp } from '../components/GpsHelp'
import { PreciseLocationHelp } from '../components/PreciseLocationHelp'
import { PrivacyPage } from './PrivacyPage'
import { deviceRefusalCopy } from '../lib/deviceRefusal'

const IPHONE_UA = 'Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Mobile/15E148'
const realUa = navigator.userAgent
const BROWSER_WORDS = /Chrome|Safari|Samsung Internet|[Bb]rauzer|[Üü]nvan sətr|Vebsayt|sayta|gizli rejim|Tətbiqlər →/

function asIphoneApp() {
  device.platform = 'ios'
  Object.defineProperty(navigator, 'userAgent', { value: IPHONE_UA, configurable: true })
}

beforeEach(() => {
  device.platform = 'web'
  Object.defineProperty(navigator, 'userAgent', { value: realUa, configurable: true })
})
afterEach(() => cleanup())

const text = () => document.body.textContent ?? ''

describe('camera help in the iPhone app', () => {
  it('a refused camera points at Ayarlar → QRLog, and at nothing of a browser', () => {
    asIphoneApp()
    render(<CameraHelp kind="denied" onRetry={() => {}} />)
    expect(text()).toContain('Ayarlar → QRLog → «Kamera»')
    expect(text()).not.toMatch(BROWSER_WORDS)
  })

  it('an unexplained failure offers the app permission and freeing the camera, not another address', () => {
    asIphoneApp()
    for (const kind of ['unknown', 'insecure'] as const) {
      render(<CameraHelp kind={kind} onRetry={() => {}} />)
      expect(text()).toContain('Ayarlar → QRLog')
      expect(text()).not.toMatch(BROWSER_WORDS)
      expect(text()).not.toMatch(/https:\/\//)
      cleanup()
    }
  })

  it('Safari on an iPhone (the website) still gets the Safari steps', () => {
    Object.defineProperty(navigator, 'userAgent', { value: IPHONE_UA, configurable: true })
    render(<CameraHelp kind="denied" onRetry={() => {}} />)
    expect(text()).toContain('Safari')
  })
})

describe('location help in the iPhone app', () => {
  it('a refused location points at Ayarlar → QRLog → Məkan', () => {
    asIphoneApp()
    render(<GpsHelp kind="denied" onRetry={() => {}} />)
    expect(text()).toContain('Ayarlar → QRLog → Məkan')
    expect(text()).not.toMatch(BROWSER_WORDS)
  })

  it('a blurred location points at the app’s own «Dəqiq Məkan» switch', () => {
    asIphoneApp()
    render(<PreciseLocationHelp />)
    // «Ayarlar», as in every other iPhone text (camera, location), not «Parametrlər».
    expect(text()).toMatch(/^.*Ayarlar.*QRLog.*Məkan.*«Dəqiq Məkan»/s)
    expect(text()).not.toContain('Parametrlər')
    expect(text()).not.toMatch(BROWSER_WORDS)
  })
})

describe('the data notice and the device card', () => {
  it('the iPhone app names the id it keeps itself; the website keeps «brauzer identifikatoru»', () => {
    asIphoneApp()
    render(<MemoryRouter><PrivacyPage /></MemoryRouter>)
    expect(screen.getByText(/Tətbiqin bu telefonda saxladığı identifikator/)).toBeTruthy()
    expect(text()).not.toContain('brauzer identifikatoru')
    cleanup()

    device.platform = 'web'
    render(<MemoryRouter><PrivacyPage /></MemoryRouter>)
    expect(screen.getByText(/Telefonunuzun brauzer identifikatoru/)).toBeTruthy()
  })

  it('the iPhone app says «only if you agreed», who compares and where to change it; the website reads as before', () => {
    asIphoneApp()
    render(<MemoryRouter><PrivacyPage /></MemoryRouter>)
    expect(text()).toContain('üz müqayisəsi yalnız razılığınızla aparılır və bunun üçün şəkillər Amazon-un Rekognition xidmətinə göndərilir')
    expect(text().match(/yalnız razı olmusunuzsa müqayisə olunur/gi)).toHaveLength(3) // the arrival, the exit and a visit
    expect(screen.getByRole('link', { name: '«Üz müqayisəsi»' }).getAttribute('href')).toBe('/menu/face-consent')
    // Neither the AI helper nor push is in the iPhone app, so the notice names no service behind them.
    expect(text()).toContain('(razı deyilsinizsə, göndərilmir). Onlar məlumatı yalnız QRLog adından emal edir.')
    expect(text()).not.toMatch(/OpenAI|köməkçi|Web Push/i)
    cleanup()

    for (const platform of ['web', 'android'] as const) {
      device.platform = platform
      render(<MemoryRouter><PrivacyPage /></MemoryRouter>)
      expect(text()).toContain('üz müqayisəsi AWS Rekognition ilə aparılır, bildirişlər Web Push ilə göndərilir, '
        + '«Süni intellekt köməkçisi» çatının cavabları OpenAI vasitəsilə hazırlanır (çata yalnız yazdığınız mesaj və '
        + 'davamiyyət göstəriciləriniz gedir — şəkilləriniz getmir). Onlar məlumatı yalnız QRLog adından emal edir.')
      expect(text().match(/etalon şəklinizlə müqayisə olunur/g)).toHaveLength(2)
      expect(text()).not.toContain('razı olmusunuzsa')
      expect(screen.queryByRole('link', { name: '«Üz müqayisəsi»' })).toBeNull()
      cleanup()
    }
  })

  it('both notices name every moment the app reads the location, not the scan alone', async () => {
    const moments = 'Yalnız QR skan edəndə, ziyarəti qeyd edəndə və ya «Yerinizi təsdiqləyin» sualına cavab verəndə — '
      + 'iş yerində olduğunuzu yoxlamaq üçün.'
    for (const platform of ['web', 'android', 'ios'] as const) {
      device.platform = platform
      render(<MemoryRouter><PrivacyPage /></MemoryRouter>)
      expect(text()).toContain(moments)
      cleanup()
      render(<MemoryRouter><ConsentGate>app</ConsentGate></MemoryRouter>)
      await screen.findByText('Məlumatlarınız haqqında')
      expect(text()).toContain(moments)
      cleanup()
    }
  })

  it('both notices say that a QRLog operator can open a check-in photo too', async () => {
    render(<MemoryRouter><PrivacyPage /></MemoryRouter>)
    expect(text()).toContain('Şübhəli girişi araşdırmaq üçün QRLog operatoru da giriş şəklini aça bilər.')
    cleanup()
    render(<MemoryRouter><ConsentGate>app</ConsentGate></MemoryRouter>)
    await screen.findByText('Məlumatlarınız haqqında')
    expect(text()).toContain('Şübhəli girişi araşdırmaq üçün QRLog operatoru da aça bilər.')
    expect(text()).not.toMatch(/yalnız (iş|işlədiyiniz) /i)
  })

  it('a phone that kept coming back as new: no private-tab advice in the app, the old words on the web', () => {
    asIphoneApp()
    const app = deviceRefusalCopy('DeviceMismatch', 'DeviceBindLimit')
    expect(app.note).toContain('Bu mənim yeni telefonumdur')
    expect(app.note).toContain('silib yenidən quraşdırmayın')
    expect(app.note).not.toMatch(BROWSER_WORDS)

    device.platform = 'web'
    expect(deviceRefusalCopy('DeviceMismatch', 'DeviceBindLimit').note).toContain('gizli rejimdə açmayın')
    device.platform = 'android'
    expect(deviceRefusalCopy('DeviceMismatch', 'DeviceBindLimit').note).toContain('gizli rejimdə açmayın')
  })
})
