import { apiRequest } from './client'

export type FieldVisitStatus = 'Assigned' | 'CheckedIn' | 'Completed' | 'Cancelled'

/** One line of the work checklist the manager set when assigning. */
export interface ChecklistItem {
  id: string
  label: string
  sortOrder: number
  isDone: boolean
  doneAtUtc: string | null
}

/** The worker's view of one of their own visits. */
export interface MyFieldVisit {
  /** Always an array (never null) — the app renders nothing when it is empty. */
  checklist: ChecklistItem[]
  checklistDone: number
  checklistTotal: number
  hasWorkPhoto: boolean
  id: string
  status: FieldVisitStatus
  selfReported: boolean
  assignedByName: string | null
  targetLabel: string | null
  targetLatitude: number | null
  targetLongitude: number | null
  targetRadiusMeters: number | null
  checkInAtUtc: string | null
  checkInDistanceMeters: number | null
  checkOutAtUtc: string | null
  note: string | null
}

/** The manager's board row — everything above plus who/where and photo flags. */
export interface BoardFieldVisit {
  id: string
  employeeId: string
  employeeName: string
  phone: string | null
  /** The worker's own branch. The board's «Hədəf» column is free text the worker typed and is not a
   *  place — this is what actually separates one park from another. */
  locationId: string | null
  locationName: string
  assignedByName: string | null
  selfReported: boolean
  status: FieldVisitStatus
  targetLabel: string | null
  targetLatitude: number | null
  targetLongitude: number | null
  targetRadiusMeters: number | null
  checkInAtUtc: string | null
  checkInLatitude: number | null
  checkInLongitude: number | null
  checkInDistanceMeters: number | null
  checkOutAtUtc: string | null
  checkOutLatitude: number | null
  checkOutLongitude: number | null
  durationMinutes: number | null
  /** SELFIE present — unchanged meaning, and deliberately NOT where work-photo state lives. */
  hasCheckInPhoto: boolean
  hasCheckOutPhoto: boolean
  /** İŞ ŞƏKLİ present — a photo of the work, never of a face. */
  hasWorkPhoto: boolean
  /** The manager's verdict on the work; null while nobody has looked. */
  reviewOk?: boolean | null
  reviewedAtUtc?: string | null
  reviewNote?: string | null
  checklistTotal: number
  checklistDone: number
  note: string | null
}

export interface GeoPhotoBody {
  /** Null when GPS could not be resolved — a check-out is recorded anyway and flagged, never refused. */
  latitude: number | null
  longitude: number | null
  photoBase64?: string | null
}

// ---- worker ----
export function getMyFieldVisits() {
  return apiRequest<MyFieldVisit[]>('/api/field-visits/mine')
}
// The three writes that record presence carry a deadline, like the QR scan's (ScanPage). Without
// one, a wedged rural uplink held «Göndərilir…» open FOREVER — the sheet disables both dismiss
// paths while sending, so the worker's only move was killing the app, mid-selfie-upload. Past the
// deadline the fetch throws, the sheet shows its retry card, and the tap can be taken again.
// (These still lack the scan path's offline queue — a server-side idempotency id for field visits
// is the missing prerequisite.)
const FIELD_WRITE_TIMEOUT_MS = 20_000

export function startFieldVisit(body: GeoPhotoBody & { targetLabel?: string | null }) {
  return apiRequest<MyFieldVisit>('/api/field-visits/start', {
    method: 'POST', body, timeoutMs: FIELD_WRITE_TIMEOUT_MS })
}
export function checkInFieldVisit(id: string, body: GeoPhotoBody) {
  return apiRequest<MyFieldVisit>(`/api/field-visits/${id}/check-in`, {
    method: 'POST', body, timeoutMs: FIELD_WRITE_TIMEOUT_MS })
}
/** `doneItemIds` is the ABSOLUTE set of ticked lines — it reconciles ticks whose own POST never
 *  reached the server, so a whole afternoon of failed ticks still lands with the departure. */
export function checkOutFieldVisit(id: string, body: GeoPhotoBody & { doneItemIds?: string[] }) {
  return apiRequest<MyFieldVisit>(`/api/field-visits/${id}/check-out`, {
    method: 'POST', body, timeoutMs: FIELD_WRITE_TIMEOUT_MS })
}
/** Ticks one line. Fire-and-forget from the app's point of view — failure is never shown as an error. */
export function setChecklistItem(id: string, itemId: string, isDone: boolean) {
  return apiRequest<{ id: string; isDone: boolean; doneAtUtc: string | null }>(
    `/api/field-visits/${id}/checklist/${itemId}`, { method: 'POST', body: { isDone } })
}
/** İŞ ŞƏKLİ. Always answers 200; `stored` tells the truth so the app can offer a retry. */
export function uploadWorkPhoto(id: string, photoBase64: string) {
  return apiRequest<{ stored: boolean; error?: string }>(
    `/api/field-visits/${id}/work-photo`, { method: 'POST', body: { photoBase64 } })
}

// ---- manager / admin ----
export interface AssignBody {
  employeeId: string
  targetLabel?: string | null
  targetLatitude?: number | null
  targetLongitude?: number | null
  targetRadiusMeters?: number | null
  visitDate?: string | null
  note?: string | null
  /** The lines the worker will tick. The server trims/de-dupes/caps — it never rejects the assign. */
  checklist?: string[] | null
}
export interface AssignablePerson {
  id: string
  fullName: string
  /** Their branch — a manager of two sites needs it to tell two same-named workers apart. */
  location: string | null
}
export function getAssignablePeople() {
  return apiRequest<AssignablePerson[]>('/api/field-visits/assignable')
}
/**
 * The manager's verdict on finished work: «həll olundu» or «həll olunmadı».
 *
 * Separate from status, which is written by the WORKER and only says they checked out. Re-callable —
 * a job put right after a rejection has to be able to change the answer.
 */
export function reviewFieldVisit(id: string, ok: boolean, note?: string) {
  return apiRequest<BoardFieldVisit | { error: string }>(`/api/field-visits/${id}/review`, {
    method: 'POST',
    body: { ok, note: note?.trim() || null },
  })
}

export function assignFieldVisit(body: AssignBody) {
  return apiRequest<{ id: string }>('/api/field-visits', { method: 'POST', body })
}
export function getFieldVisitBoard(date?: string) {
  return apiRequest<BoardFieldVisit[]>(`/api/field-visits${date ? `?date=${date}` : ''}`)
}
export function cancelFieldVisit(id: string) {
  return apiRequest<{ id: string; status: string }>(`/api/field-visits/${id}/cancel`, { method: 'POST' })
}
/** Admin closes a visit the worker never checked out of (stuck CheckedIn). Checkout is stamped now. */
/**
 * Close a visit the worker never checked out of.
 *
 * @param atUtc when they ACTUALLY left, if the admin knows it. Omitted → now, which is only right for
 *   a visit closed the same day: one left open on the 1st and closed on the 4th records three days.
 * @param reason why — required by the server, like every correction's (the owner's rule of 2026-10-15); it goes
 *   into the audit lines of the visit and of the poster day the close also closes.
 */
export function forceCheckOutFieldVisit(id: string, atUtc: string | undefined, reason: string) {
  return apiRequest<{ id: string; status: string }>(
    `/api/field-visits/${id}/force-checkout`,
    { method: 'POST', body: { atUtc: atUtc ?? null, reason } },
  )
}
// getFieldVisitPhotos is GONE with its endpoint: it minted presigned SELFIE urls for the field board.
// The only field photo an admin can now open is the work photo below, which resolves WorkPhotoKey and
// nothing else — there is no code path left here that can display a field selfie.

/** The checklist with per-item tick times — what the manager opens the visit detail for. */
export function getFieldVisitChecklist(id: string) {
  return apiRequest<{ items: ChecklistItem[] }>(`/api/field-visits/${id}/checklist`)
}
/** İŞ ŞƏKLİ — a short-lived url for the photo of the WORK. Never a face. */
export function getFieldVisitWorkPhoto(id: string) {
  return apiRequest<{ url: string | null; takenAtUtc: string | null }>(`/api/field-visits/${id}/work-photo`)
}

/**
 * Discard a completed visit that records no work — a «kabus»: the twelve-second row the app itself
 * created when a check-out landed after midnight and the real visit had rolled into yesterday.
 *
 * Cancelled, not deleted: a row that vanishes is a row nobody can ask about, and «why is there a gap
 * on the 2nd» is exactly the question these get asked. The day is recomputed without it.
 */
export function discardFieldVisit(id: string, reason?: string) {
  return apiRequest<{ id: string; status: string; minutes: number | null }>(
    `/api/field-visits/${id}/discard`,
    { method: 'POST', body: { reason: reason?.trim() || null } },
  )
}

/** A branch offered to the worker when they file their own visit, nearest first. */
export interface FieldSite {
  id: string
  name: string
  /** Metres from where they are standing, when the position was known. */
  distanceMeters: number | null
}

/**
 * What the worker can pick from: the company's branches, nearest first, and the places THEY keep
 * going back to that are not branches — Azpetrol bazası, the rowing federation, ADNSU. Nobody is
 * posted to those, so they will never be branches, and every visit used to mean typing the name
 * again. That is where «Avar çəkmə federasiası / federasiyasi / federasiyası» came from.
 */
export function getFieldSites(lat?: number, lng?: number) {
  const q = lat != null && lng != null ? `?lat=${lat}&lng=${lng}` : ''
  return apiRequest<{ sites: FieldSite[]; recent: string[] }>(`/api/field-visits/sites${q}`)
}
