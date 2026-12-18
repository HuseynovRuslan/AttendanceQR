import { createContext, useContext, useEffect, useLayoutEffect, useState, type ReactNode } from 'react'
import { getTenantBranding, type TenantBranding } from '../api/tenant'
import { applyAccent } from './accent'
import { isIosApp } from '../lib/host'

const BrandingContext = createContext<TenantBranding>({ displayName: '', color: null, logoUrl: null, disabledFeatures: [] })

/** Feature keys, kept in sync with the backend TenantFeatures catalogue. Opt-out: on unless listed. */
export const FEATURE = {
  Payroll: 'payroll',
  Announcements: 'announcements',
} as const

// Hosts that aren't a tenant subdomain (kept in sync with the backend's TenantSlug rules).
const NON_TENANT = new Set(['bax', 'api', 'www', 'localhost', 'qrlog', '127'])
const QRLOG_LOGO = '/brand/qrlog.svg'

/**
 * First-paint guess from the subdomain, so a QRLog tenant never flashes the default Bakı Abadlıq mark
 * + green for the moment before the branding API responds. Policy: bax (and non-tenant hosts) keep the
 * built-in default; every other subdomain is QRLog-branded. The API call below then fills in the exact
 * display name (and would correct the rare tenant that isn't QRLog).
 */
function guessBranding(): TenantBranding {
  // The iPhone app opens from capacitor://localhost, which looks like a non-tenant host — but it is the
  // QRLog product app, exactly like app.qrlog.az, so it carries the QRLog brand rather than the default.
  if (isIosApp()) return { displayName: '', color: '#1E70C8', logoUrl: QRLOG_LOGO, disabledFeatures: [] }
  const label = (typeof location !== 'undefined' ? location.hostname.split('.')[0] : '').toLowerCase()
  // The guess can't know a tenant's plan yet, so it assumes every feature on — the API call below
  // fills in the real disabled list. Worst case a hidden menu item flickers in for a moment.
  if (!label || label === 'bax' || NON_TENANT.has(label)) return { displayName: '', color: null, logoUrl: null, disabledFeatures: [] }
  return { displayName: '', color: '#1E70C8', logoUrl: QRLOG_LOGO, disabledFeatures: [] }
}

/** Push branding into the design system + browser tab (accent recolour, favicon, title). */
function applyBranding(b: TenantBranding) {
  if (b.color) applyAccent(b.color)
  // Favicon: a tenant's own uploaded logo if it has one; otherwise the per-host install icon at
  // /icon-512.png — nginx serves the "QRLog" wordmark there for QRLog tenants and the Bakı Abadlıq leaf
  // for bax. Never the square "QR" mark (b.logoUrl is qrlog.svg for QRLog tenants, which we skip here).
  const favicon = b.logoUrl && !b.logoUrl.endsWith('.svg') ? b.logoUrl : '/icon-512.png'
  let link = document.querySelector<HTMLLinkElement>("link[rel~='icon']")
  if (!link) {
    link = document.createElement('link')
    link.rel = 'icon'
    document.head.appendChild(link)
  }
  link.href = favicon
  if (b.displayName) document.title = `${b.displayName} — QRLog`
}

/**
 * Provides the current tenant's branding (by subdomain). Seeds a subdomain-based guess so the first
 * paint is already correct, then fetches the authoritative branding to fill in the display name.
 */
export function BrandingProvider({ children }: { children: ReactNode }) {
  const [branding, setBranding] = useState<TenantBranding>(guessBranding)

  // Apply the guessed accent/favicon before the browser paints — kills the default-branding flash.
  useLayoutEffect(() => {
    applyBranding(guessBranding())
  }, [])

  useEffect(() => {
    void getTenantBranding().then((r) => {
      // Ignore an EMPTY branding response (a non-tenant host such as app.qrlog.az resolves no tenant):
      // keep the guessed QRLog branding instead of blanking it to the default mark.
      if (r.status === 200 && r.data && 'displayName' in r.data && (r.data.displayName || r.data.color)) {
        setBranding(r.data)
        applyBranding(r.data)
      }
    })
  }, [])

  return <BrandingContext.Provider value={branding}>{children}</BrandingContext.Provider>
}

// eslint-disable-next-line react-refresh/only-export-components
export function useBranding(): TenantBranding {
  return useContext(BrandingContext)
}

/** Is a feature on for the current tenant? Unlisted (or a backend that predates the field) → on. */
// eslint-disable-next-line react-refresh/only-export-components
export function useFeatureEnabled(key: string): boolean {
  const { disabledFeatures } = useContext(BrandingContext)
  return !(disabledFeatures ?? []).includes(key)
}
