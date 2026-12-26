import { apiRequest } from './client'

/** What a reader should make of a visit (backend SiteVisitRules.StatusOf). */
export type SiteVisitStatus = 'Verified' | 'Pending' | 'NeedsReview' | 'Approved' | 'Rejected'

/** The face check's own word (backend SiteVisitFaceStatus). */
export type SiteVisitFaceStatus = 'Pending' | 'Verified' | 'Mismatch' | 'NoFace' | 'MultiFace' | 'NoReference' | 'Unverifiable' | 'Skipped'

/** One site visit («sahə ziyarəti») as the screens are sent it (backend SiteVisitViews.View). Never the photo. */
export interface SiteVisit {
  id: string
  employeeId: string
  employeeName: string
  position: string | null
  locationName: string | null
  structureName: string | null
  /** When the visit happened — the phone's moment for a visit sent from the offline queue. */
  visitedAtUtc: string
  /** When the server got it. */
  receivedAtUtc: string
  /** When the face check answered; null while it waits. */
  faceCheckedAtUtc: string | null
  wasOffline: boolean
  /** The phone's clock could not be believed: the visit carries the server's time instead. */
  clockAdjusted: boolean
  /** Sent from the offline queue more than 24 hours after the phone says it was made (or with no time from the phone):
   *  it waits for a manager even when the face matched — the time rests on the phone's clock alone. */
  syncedLate: boolean
  latitude: number
  longitude: number
  accuracyMeters: number | null
  lowAccuracy: boolean
  mockLocation: boolean | null
  note: string | null
  status: SiteVisitStatus
  faceStatus: SiteVisitFaceStatus
  faceScore: number | null
  review: 'None' | 'Approved' | 'Rejected'
  reviewedByName: string | null
  reviewedAtUtc: string | null
  reviewNote: string | null
  /** The selfie is kept and this visit is one whose photo may be looked at (flagged or decided). */
  photoAvailable: boolean
  /** The selfie aged out of the retention period. */
  photoExpired: boolean
  own: boolean
}

/** What the app sends for one visit. `clientVisitId` makes a resend the same visit. */
export interface SiteVisitBody {
  clientVisitId: string
  latitude: number
  longitude: number
  accuracyMeters: number | null
  /** The phone's clock (ISO) at the moment of the visit. */
  capturedAtUtc: string
  /** Sent from the queue afterwards: the server believes capturedAtUtc and checks the face in the background. */
  offline: boolean
  mockLocation: boolean | null
  note: string | null
  photoBase64: string
}

export interface SiteVisitList {
  items: SiteVisit[]
  /** More than the list holds matched — narrow the dates. */
  truncated: boolean
  from: string
  to: string
}

type Err = { error: string }

/** A visit's request carries a selfie; on one bar of signal it may take a while, but never for ever. */
export const RECORD_TIMEOUT_MS = 30_000

// ---- the visitor ------------------------------------------------------------------------------------------------

/** GET /api/site-visits/mine — the caller's own visits, newest first. */
export function getMySiteVisits(days = 30) {
  return apiRequest<SiteVisit[] | Err>(`/api/site-visits/mine?days=${days}`)
}

/**
 * POST /api/site-visits — record a visit. Safe to send again with the same clientVisitId. `token` sends it as a saved
 * profile on this phone (the queue, for a visit made under another account).
 */
export function recordSiteVisit(body: SiteVisitBody, options: { token?: string } = {}) {
  return apiRequest<SiteVisit | Err>('/api/site-visits', {
    method: 'POST',
    body,
    timeoutMs: RECORD_TIMEOUT_MS,
    ...(options.token ? { token: options.token } : {}),
  })
}

// ---- management -------------------------------------------------------------------------------------------------

export type SiteVisitFilter = 'all' | 'verified' | 'pending' | 'review' | 'approved' | 'rejected'

/** GET /api/admin/site-visits — the visits this person may see, newest first. Without dates: the last seven days. */
export function getSiteVisits(params: {
  from?: string; to?: string; employeeId?: string; structureId?: string; locationId?: string; status?: SiteVisitFilter
} = {}) {
  const qs = new URLSearchParams()
  for (const [k, v] of Object.entries(params)) if (v) qs.set(k, v)
  const q = qs.toString()
  return apiRequest<SiteVisitList | Err>(`/api/admin/site-visits${q ? `?${q}` : ''}`)
}

/** GET /api/admin/site-visits/review-count — visits in reach that wait for a decision (the menu badge). */
export function getSiteVisitReviewCount() {
  return apiRequest<{ count: number } | Err>('/api/admin/site-visits/review-count')
}

/** GET /api/admin/site-visits/{id}/photo — the selfie beside the reference, for a flagged or decided visit only. */
export function getSiteVisitPhoto(id: string) {
  return apiRequest<{ visitPhotoUrl: string; referencePhotoUrl: string | null } | Err>(`/api/admin/site-visits/${id}/photo`)
}

/** POST /api/admin/site-visits/{id}/review — accept or reject a visit the face check did not confirm. */
export function reviewSiteVisit(id: string, body: { approve: boolean; note?: string }) {
  return apiRequest<SiteVisit | Err>(`/api/admin/site-visits/${id}/review`, { method: 'POST', body })
}
