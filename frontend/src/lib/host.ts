import { Capacitor } from '@capacitor/core'

/* Marketing site */
export const LANDING_URL = 'https://qrlog.az/'
export const LANDING_PRIVACY_URL = 'https://qrlog.az/mexfilik/'

/**
 * The single-URL native app is served from a company-neutral host (app.qrlog.az / the TWA), so it has
 * no subdomain to resolve the tenant from. In that mode the login goes through the cross-tenant
 * app-login endpoint and the branding stays the QRLog product brand. The subdomain web (bax.qrlog.az…)
 * is unaffected.
 */
export function isAppMode(): boolean {
  // The iPhone app carries its own copy of the site and opens it from capacitor://localhost, so its
  // hostname is "localhost", not "app". It has no tenant subdomain either, so it needs the same
  // cross-tenant login and product branding as app.qrlog.az. See isIosApp() below.
  if (isIosApp()) return true
  if (typeof location === 'undefined') return false
  return location.hostname.split('.')[0].toLowerCase() === 'app'
}

/**
 * Is the page running inside the iPhone app?
 *
 * The iPhone app differs from the Android one: Android opens the live site (capacitor.config.ts →
 * server.url), while the iPhone app ships the built files inside the app and opens them from
 * capacitor://localhost. So the hostname cannot tell us anything there, and the platform reported by
 * the Capacitor bridge is the only reliable signal. In a browser (Safari included) getPlatform() is
 * 'web', so a website opened on an iPhone is NOT the iPhone app.
 */
export function isIosApp(): boolean {
  return Capacitor.isNativePlatform() && Capacitor.getPlatform() === 'ios'
}

/**
 * Addresses the iPhone app does not open: the admin panel, the group console, the kiosk and the design
 * prototype. The iPhone app is the employee app only (owner's decision P-071); those surfaces stay on
 * the web. App.tsx sends them to /home there. Case-insensitive, because the router matches paths that
 * way too; "/administrator" is not "/admin". Read as the router reads it: percent escapes decoded
 * ("/%61dmin" is /admin to the router) and extra leading slashes ignored.
 */
export function isWebOnlyPath(pathname: string): boolean {
  let path = pathname
  try {
    path = decodeURIComponent(pathname)
  } catch {
    // A broken escape: the router cannot decode it either, so it is tested as written.
  }
  return /^\/+(admin|hq|kiosk|prototip)(\/|$)/i.test(path)
}

/**
 * Səhifə Android tətbiqinin (Capacitor) içində açılıbmı?
 *
 * isAppMode() bunu ayıra bilmir: Android tətbiqi də elə https://app.qrlog.az saytını açır
 * (capacitor.config.ts → server.url), ona görə adi brauzerdə app.qrlog.az açanda da isAppMode() true verir.
 * Capacitor isə tətbiqin içində öz körpüsünü (bridge) səhifəyə qoşur və isNativePlatform() yalnız orada
 * true qaytarır. lib/push.ts də tətbiqi eyni yolla tanıyır.
 *
 * Diqqət: köhnə TWA tətbiqi (az.qrlog.app.twa) Chrome-un içində işləyir, Capacitor körpüsü yoxdur —
 * orada bu funksiya false qaytarır, yəni TWA adi brauzer kimi görünür.
 */
export function isNativeApp(): boolean {
  return Capacitor.isNativePlatform()
}

/**
 * The platform operator console lives on its own host (admin.qrlog.az), separate from every customer
 * company. It has no tenant subdomain, so — like the app — login goes through a cross-tenant endpoint
 * (operator-login, which additionally requires the super-admin allowlist). On this host the app renders
 * the operator shell, not a company's employee/admin app.
 */
export function isOperatorHost(): boolean {
  if (typeof location === 'undefined') return false
  return location.hostname.split('.')[0].toLowerCase() === 'admin'
}
