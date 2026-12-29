import { useSyncExternalStore } from 'react'
import { getToken } from '../api/client'
import { decodeJwt } from './jwt'

/**
 * The company's OPT-IN features (backend `TenantFeatures.OptIn`) as this session last heard them.
 *
 * Opt-in means OFF until the platform operator switches one on for the company — so here an unknown answer is OFF
 * too (fail-closed), the opposite of the older opt-out flags in `BrandingContext`. The server refuses a switched-off
 * feature's endpoints on every request; this only decides what is SHOWN.
 *
 * Where the answer comes from: the signed-in calls, never the anonymous branding one — `/api/attendance/me/profile`
 * in the employee app and `/api/me/access` in the panel. The Android app runs on a host that resolves no company,
 * where branding is empty, and a feature that is off has to stay hidden there too.
 *
 * Kept per person in localStorage, so the employee app opened with no signal shows what it last knew, and a shared
 * brigade phone never shows one person's switches to another. Refreshed whenever the profile or the panel's access
 * is read again (the panel re-reads it each time the tab comes back into view).
 */
export const COMPANY_FEATURE = {
  SiteVisits: 'site_visits',
  HourlyLeave: 'hourly_leave',
  ExitFaceCheck: 'exit_face_check',
  /** The HR module (HR Faza 1A): the HR card and list. Off until the operator switches it on. */
  HrLeave: 'hr_leave',
} as const
export type CompanyFeature = (typeof COMPANY_FEATURE)[keyof typeof COMPANY_FEATURE]

const STORAGE_KEY = 'attendanceqr.companyFeatures'

type Stored = Record<string, string[]>

const listeners = new Set<() => void>()
// When storage is unavailable (private mode, quota) the answer still holds for this session.
const memory: Stored = {}
let cache: Stored | null = null

function readStored(): Stored {
  if (cache) return cache
  try {
    const parsed: unknown = JSON.parse(localStorage.getItem(STORAGE_KEY) ?? '{}')
    cache = parsed && typeof parsed === 'object' && !Array.isArray(parsed) ? (parsed as Stored) : {}
  } catch {
    cache = {}
  }
  return cache
}

function currentEmployee(): string | null {
  const token = getToken()
  return token ? (decodeJwt(token)?.sub ?? null) : null
}

function featuresOf(employeeId: string): string[] {
  const list = memory[employeeId] ?? readStored()[employeeId]
  return Array.isArray(list) ? list : []
}

/** Store what the server just said for this person. A no-op when nothing changed, so listeners do not churn. */
export function rememberCompanyFeatures(features: readonly unknown[], employeeId: string | null = currentEmployee()) {
  if (!employeeId) return
  const next = [...new Set(features.filter((k): k is string => typeof k === 'string'))].sort()
  const prev = [...featuresOf(employeeId)].sort()
  if (prev.length === next.length && prev.every((k, i) => k === next[i])) return

  const all = { ...readStored(), [employeeId]: next }
  memory[employeeId] = next
  try {
    localStorage.setItem(STORAGE_KEY, JSON.stringify(all))
    cache = all
  } catch {
    // Storage full or blocked: the in-memory copy above is used for the rest of the session.
  }
  for (const l of listeners) l()
}

/** Is this opt-in feature on for the signed-in person's company? Unknown → off. */
export function companyFeatureOn(key: CompanyFeature, employeeId: string | null = currentEmployee()): boolean {
  return employeeId ? featuresOf(employeeId).includes(key) : false
}

function subscribe(listener: () => void) {
  listeners.add(listener)
  return () => {
    listeners.delete(listener)
  }
}

/** React view of {@link companyFeatureOn}: re-renders when a fresh answer changes it. */
export function useCompanyFeature(key: CompanyFeature): boolean {
  return useSyncExternalStore(subscribe, () => companyFeatureOn(key), () => false)
}

/** Tests only: forget everything held in memory. */
export function resetCompanyFeaturesForTests() {
  cache = null
  for (const k of Object.keys(memory)) delete memory[k]
}
