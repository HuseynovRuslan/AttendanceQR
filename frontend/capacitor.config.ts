import { existsSync, readFileSync } from 'node:fs'
import { join } from 'node:path'
import type { CapacitorConfig } from '@capacitor/cli'
import { pickPlatformConfig, STAMP_FILE, type Profile } from './scripts/ios-build'

/**
 * Native Android shell (Capacitor) for the QRLog attendance app. Unlike the TWA, this runs the site in
 * a native WebView, so camera / location / notification permissions are the APP's own native Android
 * permissions (Settings → Apps → QRLog → Permissions) instead of Chrome site settings.
 *
 * server.url points at the live company-neutral host: the app is a thin native wrapper around the same
 * PWA, so a web deploy updates the app instantly (no re-publish), the service worker still gives
 * offline scanning, and login goes through the cross-tenant app-login endpoint.
 */
const android: CapacitorConfig = {
  appId: 'az.qrlog.app',
  appName: 'QRLog',
  webDir: 'dist',
  server: {
    url: 'https://app.qrlog.az',
    cleartext: false,
  },
}

/**
 * The iPhone app (employees only) is not a wrapper around the live site: its pages are packed inside the app
 * from dist/, so there is deliberately no `server` here. Which API it calls was fixed when dist/ was built,
 * by the profile in QRLOG_IOS_PROFILE (test or release); see scripts/ios-build.ts for the checks.
 *
 * add ios sets up Xcode from the verified profile. sync ios also copies this identity into the app, but
 * does not rename an existing Xcode target. CI must still check the target and the compiled product.
 *
 * - contentInset 'always': the page starts below the status bar and above the home indicator.
 * - webContentsDebuggingEnabled false: Safari on a Mac cannot inspect the app's page, even in a test build.
 * - includePlugins []: no native plugin is built into the iPhone app. The only one installed is push notifications,
 *   and the first iPhone builds have no push (the page never calls it on iOS: lib/push.ts). Without this, Xcode would
 *   still compile the push plugin in, and App Store Connect may warn about a push entitlement the app does not have.
 *   A plugin the iPhone app needs later is named here.
 */
const ios = (profile: Profile): CapacitorConfig => ({
  appId: profile.bundleId,
  appName: profile.name === 'test' ? 'QRLog Test' : 'QRLog',
  webDir: android.webDir,
  ios: {
    contentInset: 'always',
    ...(profile.name === 'test' ? { backgroundColor: '#77BDFF' } : {}),
    webContentsDebuggingEnabled: false,
    includePlugins: [],
  },
})

// The Capacitor command line reads this file for every command. `npx cap sync android` gets the Android
// settings above, unchanged; `npx cap sync ios` gets the iPhone settings, but only after the checks pass;
// `npx cap sync` with no platform is refused, so the iPhone project can never receive the live-server address.
const stampPath = join(process.cwd(), android.webDir ?? 'dist', STAMP_FILE)

export default pickPlatformConfig({
  argv: process.argv,
  env: process.env,
  android,
  ios,
  readStamp: () => (existsSync(stampPath) ? readFileSync(stampPath, 'utf8') : null),
})
