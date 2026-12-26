// @vitest-environment jsdom
// The iPhone app (Capacitor, platform 'ios') beside the same code on the web and in the Android app: what tells
// them apart, where an Admin lands (P-071: employees' screens only), that push is off completely (T-106), and that
// telemetry files the iPhone under its own name. Synthetic data; nothing is sent anywhere.
import { beforeEach, describe, expect, it, vi } from 'vitest'

const device = vi.hoisted(() => ({ platform: 'web' as 'web' | 'android' | 'ios' }))
const net = vi.hoisted(() => ({ calls: [] as { path: string; body: unknown }[] }))
const plugin = vi.hoisted(() => ({ calls: [] as string[] }))

vi.mock('@capacitor/core', () => ({
  Capacitor: { isNativePlatform: () => device.platform !== 'web', getPlatform: () => device.platform },
  // Any native plugin (MockLocation…): every call is written down, so a test can say none was made.
  registerPlugin: (name: string) =>
    new Proxy({}, { get: (_target, method) => async () => { plugin.calls.push(`${name}.${String(method)}`); return {} } }),
}))
vi.mock('@capacitor/push-notifications', () => ({
  PushNotifications: new Proxy({}, {
    get: (_target, method) => async () => {
      plugin.calls.push(`PushNotifications.${String(method)}`)
      return { receive: 'granted', remove: () => {} }
    },
  }),
}))
vi.mock('../api/client', () => ({
  getToken: () => 'synthetic.token.value',
  apiRequest: vi.fn(async (path: string, o: { body?: unknown } = {}) => {
    net.calls.push({ path, body: o.body })
    return { status: 200, data: null }
  }),
}))

import { isAppMode, isIosApp, isNativeApp, isWebOnlyPath } from './host'
import { reverseGeocode } from './geo'
import { roleHome } from './jwt'
import {
  disablePush, enablePush, initNativePush, isSubscribed, knownSubscribed, markPushGateShown, pushPermission,
  pushServerEnabled, pushSupported, resyncPushForToken, shouldShowPushGate,
} from './push'
import { mockLocationNow } from './mockLocation'
import { timingReset, timingSummary } from './scanTiming'
import { reportClientError, resetClientErrorReports } from './clientErrors'
import { installNudgeActive } from '../components/InstallHint'
import { registerServiceWorker } from './registerSW'

beforeEach(() => {
  device.platform = 'web'
  net.calls = []
  plugin.calls = []
  localStorage.clear()
})

describe('which app is this', () => {
  it('skips service worker registration on a production iOS build, with the web as a control', () => {
    vi.stubEnv('PROD', true)
    const register = vi.fn().mockResolvedValue({})
    const page = new EventTarget()
    vi.stubGlobal('window', page)
    vi.stubGlobal('navigator', { serviceWorker: { register } })
    try {
      device.platform = 'ios'
      registerServiceWorker()
      page.dispatchEvent(new Event('load'))
      expect(register).not.toHaveBeenCalled()
      device.platform = 'web'
      registerServiceWorker()
      page.dispatchEvent(new Event('load'))
      expect(register).toHaveBeenCalledExactlyOnceWith('/sw.js', { updateViaCache: 'none' })
    } finally {
      vi.unstubAllGlobals()
      vi.unstubAllEnvs()
    }
  })

  it('a browser is neither app, Safari on an iPhone included', () => {
    expect(isIosApp()).toBe(false)
    expect(isNativeApp()).toBe(false)
    expect(isAppMode()).toBe(false) // the test page is on localhost, not app.…
  })

  it('the Android app is native but not the iPhone app', () => {
    device.platform = 'android'
    expect(isNativeApp()).toBe(true)
    expect(isIosApp()).toBe(false)
  })

  it('the iPhone app is native, is the iPhone app, and logs in like app.qrlog.az (cross-company)', () => {
    device.platform = 'ios'
    expect(isNativeApp()).toBe(true)
    expect(isIosApp()).toBe(true)
    expect(isAppMode()).toBe(true) // its page is capacitor://localhost, so the hostname cannot say so
  })
})

describe('roleHome: where each role lands after login', () => {
  it('web and Android are unchanged: Admin and Manager go to the admin panel', () => {
    for (const platform of ['web', 'android'] as const) {
      device.platform = platform
      expect(roleHome('Admin')).toBe('/admin')
      expect(roleHome('Manager')).toBe('/admin')
      expect(roleHome('Employee')).toBe('/home')
      expect(roleHome(null)).toBe('/home')
    }
  })

  it('on the iPhone everybody lands on the employee home (P-071)', () => {
    device.platform = 'ios'
    for (const role of ['Admin', 'Manager', 'Employee', null, undefined] as const) expect(roleHome(role)).toBe('/home')
  })
})

describe('isWebOnlyPath: the addresses the iPhone app sends back to /home (App.tsx)', () => {
  it('covers the admin panel, the group console, the kiosk and the prototype, in any case', () => {
    for (const path of ['/admin', '/admin/', '/admin/employees', '/ADMIN/leaves', '/hq', '/hq/map', '/kiosk',
      '/kiosk/abc', '/prototip/tesdiq']) {
      expect(isWebOnlyPath(path)).toBe(true)
    }
  })

  it('reads an address as the router does: percent escapes and extra slashes do not get past it', () => {
    for (const path of ['/%61dmin', '/%41DMIN/employees', '/admin%2Fleaves', '//admin', '///hq/map', '/kiosk%2F',
      '/%70rototip']) {
      expect(isWebOnlyPath(path)).toBe(true)
    }
    // A broken escape is tested as written, and an employee screen stays an employee screen.
    expect(isWebOnlyPath('/admin/%E0%A4%A')).toBe(true)
    expect(isWebOnlyPath('/scan%E0%A4%A')).toBe(false)
    expect(isWebOnlyPath('/%73can')).toBe(false)
  })

  it('leaves every employee screen alone, and words that only start the same', () => {
    for (const path of ['/', '/home', '/scan', '/stats', '/menu', '/login', '/notifications', '/privacy',
      '/administrator', '/hqx', '/kiosks', '/home/admin']) {
      expect(isWebOnlyPath(path)).toBe(false)
    }
  })

  it('cannot loop: wherever the iPhone app lands a role, that is not a web-only address', () => {
    device.platform = 'ios'
    for (const role of ['Admin', 'Manager', 'Employee', null] as const) expect(isWebOnlyPath(roleHome(role))).toBe(false)
  })
})

describe('push on the iPhone app: off, quietly and completely (T-106)', () => {
  it('asks the phone nothing, sends nothing, claims nothing', async () => {
    device.platform = 'ios'
    initNativePush()
    expect(pushSupported()).toBe(false)
    expect(pushPermission()).toBe('unsupported')
    expect(await isSubscribed()).toBe(false)
    expect(knownSubscribed()).toBe(false)
    expect(await pushServerEnabled()).toBe(false)
    expect(await enablePush()).toBe('unsupported')
    expect(await resyncPushForToken('synthetic.token.value')).toBe('skipped')
    expect(shouldShowPushGate()).toBe(false)
    markPushGateShown()
    expect(await disablePush()).toBe(true)

    expect(plugin.calls).toEqual([]) // no permission prompt, no register(), no listener
    expect(net.calls).toEqual([]) // no subscription sent to the server
  })

  it('the Android app still offers push (the mocks can tell the two apart)', () => {
    device.platform = 'android'
    expect(pushSupported()).toBe(true)
  })
})

describe('Android-only extras stay off on the iPhone', () => {
  it('the mock-location check answers «unknown» at once, without calling the Android plugin', async () => {
    device.platform = 'ios'
    expect(await mockLocationNow()).toBeNull()
    expect(plugin.calls).toEqual([])
  })

  it('the «add to home screen» nudge never shows: the iPhone app is already installed', () => {
    device.platform = 'ios'
    expect(installNudgeActive()).toBe(false)
  })
})

describe('the position of an employee', () => {
  it('never goes to the outside address service from the iPhone app, with the web and Android as a control', async () => {
    const asked = vi.fn(async () => new Response(JSON.stringify({ address: { village: 'Synthetic', road: 'Street' } })))
    vi.stubGlobal('fetch', asked)
    try {
      device.platform = 'ios'
      expect(await reverseGeocode(40.4, 49.8)).toBeNull()
      expect(asked).not.toHaveBeenCalled()
      for (const platform of ['web', 'android'] as const) {
        device.platform = platform
        expect(await reverseGeocode(40.4, 49.8)).toBe('Synthetic, Street')
      }
      expect(asked).toHaveBeenCalledTimes(2)
    } finally {
      vi.unstubAllGlobals()
    }
  })
})

describe('telemetry files the iPhone app under its own name', () => {
  it('scan timings', () => {
    timingReset()
    device.platform = 'ios'
    expect(timingSummary().platform).toBe('ios-app')
    device.platform = 'android'
    expect(timingSummary().platform).toBe('android-app')
    device.platform = 'web'
    expect(['ios-app', 'android-app']).not.toContain(timingSummary().platform)
  })

  it('error reports', async () => {
    resetClientErrorReports()
    device.platform = 'ios'
    reportClientError(new Error('synthetic failure on the iPhone'))
    await vi.waitFor(() => expect(net.calls.length).toBe(1))
    expect(net.calls[0].path).toBe('/api/telemetry/error')
    expect((net.calls[0].body as { platform: string }).platform).toBe('ios-app')
  })
})
