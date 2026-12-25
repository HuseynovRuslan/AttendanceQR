import { activeEmployeeId, apiRequest } from './client'
import { rememberCompanyFeatures } from '../lib/companyFeatures'
import { FACE_CONSENT_TEXT, rememberFaceConsent, type FaceConsentAnswer } from '../lib/faceConsent'
import { type AttendanceReport } from './admin'

/** POST /api/attendance/reason — attach a late-arrival ("late") or early-departure ("early") reason to
 * the caller's own record. Skippable, so failures are non-fatal. */
export function submitAttendanceReason(recordId: string, kind: 'late' | 'early', reason: string) {
  return apiRequest<{ ok: boolean } | { error: string }>('/api/attendance/reason', {
    method: 'POST',
    body: { recordId, kind, reason },
  })
}

export interface AttendanceRecord {
  recordId: string
  attendanceDate: string // "yyyy-MM-dd"
  locationId: string
  checkInAtUtc: string | null
  checkOutAtUtc: string | null
  status: 'OnTime' | 'Late' | 'Absent' | 'Incomplete'
  // Face audit (optional — older backends omit).
  faceMatchScore?: number | null
  faceMatchStatus?: string
  // Name of the admin/manager who set this record by hand (null/absent for a real scan).
  manualByName?: string | null
  /** The check-out came from this employee's own field check-out — they went home from the site
   *  rather than back past the poster. NOT a manual entry: it carries their GPS and selfie. */
  closedByFieldVisit?: boolean
  /** No poster scan on this date — the times come from a field visit. recordId is empty for these. */
  isFieldDay?: boolean
  /** The person corrected this day themselves — only possible where nobody else could; «öz düzəlişi». */
  selfCorrected?: boolean
  /** Only on /me/today: the day is closed as it stands, but a scan NOW would open another stretch of
   *  it — back at the centre after a field visit, or a split shift's second window. The server's
   *  answer; the phone must not decide «finished» on its own (it used to, and hid the button). */
  mayScanAgain?: boolean
  /**
   * Only on /me/today: today has no row of its own, and this is the PREVIOUS company day's stretch, still open, which a
   * scan now would close — a fixed overnight shift before noon, or a flexible session open up to sixteen hours. Its
   * `attendanceDate` is that day and `checkOutAtUtc` is null. A scan now is its check-out, not an arrival: no selfie
   * (Faza 1.1, N2). Absent or false in every other case; an older server never sends it.
   */
  carriedOver?: boolean
  /** «Çıxış selfisi» — the exit face check on this day's check-out: null/absent where it did not apply. A missing
   *  selfie is NotChecked with its reason (checkOutPhotoMissing, an ExitPhotoMissing code), never a verdict. */
  checkOutFaceMatchStatus?: string | null
  checkOutFaceMatchScore?: number | null
  checkOutPhotoMissing?: string | null
  /** The exit selfie is in storage (the board's flag of the same name). An older server never sends it. */
  hasCheckOutPhoto?: boolean
}

/**
 * Whose answer a caller is about to keep on the phone under that person's name (lib/todayCache). With `asOwner` the
 * request speaks as that person even if the phone has switched to another account meanwhile (api/client) — so the
 * answer kept under A's name is A's, never B's. Null or absent: the active session, as always.
 */
export interface OwnerOption {
  asOwner?: string | null
}

function asOwnerOf(options: OwnerOption): { asOwner?: string } {
  return options.asOwner ? { asOwner: options.asOwner } : {}
}

/** GET /api/attendance/me — this employee's full check-in/out history, newest first. Self-scoped
 * server-side from the JWT, no params. */
export function getMyAttendance(options: OwnerOption = {}) {
  return apiRequest<AttendanceRecord[]>('/api/attendance/me', asOwnerOf(options))
}

/** GET /api/attendance/me/today — just today's record (null if none yet), or last night's stretch still open
 *  (`carriedOver`). Cheap, single indexed row; the Scan page waits on this before opening the camera, so it must not
 *  pull the whole history. */
export function getMyToday(options: OwnerOption = {}) {
  return apiRequest<AttendanceRecord | null>('/api/attendance/me/today', asOwnerOf(options))
}

/**
 * Did /me/today ANSWER? 200 with the record — or 204 when there is no scan yet today, because ASP.NET
 * turns `Ok(null)` into No Content. Reading only 200 as an answer made every person who had not yet
 * checked in look like a phone with no connection: «İnternet yoxdur» on a phone with full Wi-Fi.
 */
export function todayAnswered(status: number): boolean {
  return status === 200 || status === 204
}

/**
 * Why the day could not be read — said to the employee in those words. A request that throws is not
 * proof of no signal: a server down behind a live proxy fails the same way. Only the phone's own
 * «offline» flag is.
 */
export function whyUnreachable(): 'offline' | 'server' {
  return typeof navigator !== 'undefined' && navigator.onLine === false ? 'offline' : 'server'
}

/** POST /api/attendance/scan-failure — report a scan that never left the phone (no GPS, permission
 * denied, position too coarse). Fire-and-forget: the employee's flow never waits on it, and the
 * server de-duplicates retries — but the attempt now shows up in the admin "Problemlər" screen
 * instead of vanishing. */
/** `scanAtUtc` is WHEN the scan was taken, for an offline report sent later — the audit row's own
 *  timestamp is the moment of reporting, so without it an admin cannot tell which day was lost. */
/** Which OS and what the browser thinks of the geolocation permission, best-effort and never throwing. */
async function failureTags(): Promise<{ platform: string; permissionState: string }> {
  try {
    const { platform, permissionState } = await import('../lib/geo')
    return { platform: platform(), permissionState: await permissionState() }
  } catch {
    return { platform: 'other', permissionState: 'unknown' }
  }
}

export async function reportScanFailure(
  reason: string,
  accuracyMeters?: number,
  scanAtUtc?: string,
  /**
   * WHOSE failure this is — the employee id stamped when it was raised (lib/scanFailures). Sent with that person's own
   * token, chosen only once the tags below are in (RequestOptions.asOwner); throws OwnerUnavailableError when the phone
   * no longer holds one. Absent: the active session, as before.
   */
  asOwner?: string,
) {
  // Platform + permission state collected HERE, not at the call sites: every failure report should
  // carry them, and there are a dozen callers. 62 of 132 GPS-blocked people had phones that WORKED
  // and then broke — without knowing the platform, the "iOS Bir dəfə icazə ver" theory was untestable.
  const { platform, permissionState } = await failureTags()
  return apiRequest<void>('/api/attendance/scan-failure', {
    method: 'POST',
    body: {
      reason, accuracyMeters: accuracyMeters ?? null, scanAtUtc: scanAtUtc ?? null,
      platform, permissionState,
    },
    ...(asOwner ? { asOwner } : {}),
  })
}

export interface MyDeviceStatus {
  bound: boolean
  /** Killed by an admin — a scan will NOT adopt it back; the employee has to ask. */
  revoked: boolean
  deviceLabel: string | null
  boundAtUtc: string | null
  activeDeviceCount: number
  autoBindEnabled: boolean
  /** The employee's assigned location, for the pre-scan geofence check (null if none). */
  location: { id?: string; name: string; latitude: number; longitude: number; radiusMeters: number } | null
  /** Every active branch of the company — the scan accepts any of them, so the pre-check must too.
   *  Optional: a phone running a cached bundle against an older server simply falls back to the
   *  assigned branch above. */
  locations?: { id?: string; name: string; latitude: number; longitude: number; radiusMeters: number }[]
}

/** GET /api/attendance/me/device — is THIS browser bound to my account? Safari and the installed app
 * are separate contexts, so an employee can be bound in one and not the other without knowing. */
export function getMyDeviceStatus(fingerprint: string) {
  return apiRequest<MyDeviceStatus>(`/api/attendance/me/device?fingerprint=${encodeURIComponent(fingerprint)}`)
}

export interface MyProfile {
  fullName: string
  /** Null for phone-only employees (email became optional). */
  email: string | null
  role: string
  position: string | null
  locationName: string | null
  /** The assigned branch's id — the scan screen routes by PLACE (inside MY branch vs another one). */
  locationId?: string
  /** False when this branch's radius only MEASURES: the pre-check must not refuse what the server
   *  accepts (see Location.RequireGeofence). Absent on an older server — then the fence is enforced,
   *  which is what it has always done. */
  requireGeofence?: boolean
  /** Full date of birth "yyyy-MM-dd" (null if unset) — for the home-screen birthday greeting. */
  birthDate?: string | null
  /** False when an admin has waived the check-in selfie for this employee. */
  photoRequired?: boolean
  /** True when an admin has granted this employee field/mobile check-in ("Sahə ziyarəti"). Gates the
   *  menu row + the home self-report; off by default so a plain office worker never sees any of it. */
  canFieldCheckIn?: boolean
  /** This employee's branch has no QR poster: check-in is a selfie + GPS from the home screen, and the
   *  scan screen must not open the QR camera. Decided by the branch (Location.QrlessCheckIn), so a new
   *  hire assigned there is right without anybody ticking a box. */
  qrlessCheckIn?: boolean
  /** May this person take part in a shared brigade phone? Gates the account switcher: without it the
   *  server refuses to adopt the handset, so the button could only ever fail at the poster. */
  canShareDevice?: boolean
  /** Whether a profile picture is set. Deliberately not a URL — see getMyAvatar. */
  hasAvatar?: boolean
  /** When it last changed; the client's cached copy is stale when this differs. */
  avatarUpdatedAtUtc?: string | null
  /** True until the employee has accepted the data-processing notice — the app blocks until then. */
  consentRequired?: boolean
  /** The employee's own answer on comparing their selfies by the face service, and the version of the text it has to be
   *  given to (lib/faceConsent). Absent on an older server. */
  faceConsent?: FaceConsentAnswer
  faceConsentText?: number
  /** Check-ins this month whose photo showed no face — shown to the employee themselves. */
  unverifiedCheckIns?: number
  /** Whether the most recent check-in was one of them; the scan screen warns before the camera opens. */
  lastCheckInUnverified?: boolean
  /** The employee's effective shift hours ("HH:mm"), so the home screen can tell when a still-open
   *  check-in is overdue (shift is over) and nudge them to check out. */
  shiftStart?: string | null
  shiftEnd?: string | null
  /** «Elastik qrafik»: no hours (shiftStart/shiftEnd are null) — come and go any time, several sessions a day. */
  isFlexible?: boolean
  /** The company's opt-in features that are switched on (see lib/companyFeatures). Absent = none known. */
  features?: string[]
}

/** Records the employee's acceptance of the data-processing notice. Idempotent — the first
 *  acceptance is the one that stands. */
export function acceptConsent() {
  return apiRequest<{ acceptedAtUtc: string } | { error: string }>('/api/attendance/me/consent', {
    method: 'POST',
  })
}

/** The answer on face comparison, given or changed (POST /api/attendance/me/face-consent). Kept on the phone only once
 *  the server has it. */
export async function answerFaceConsent(agree: boolean, options: OwnerOption = {}) {
  const owner = options.asOwner ?? activeEmployeeId()
  const r = await apiRequest<{ faceConsent: FaceConsentAnswer } | { error: string }>('/api/attendance/me/face-consent', {
    method: 'POST',
    body: { agree, textVersion: FACE_CONSENT_TEXT },
    ...asOwnerOf(options),
  })
  if (r.status === 200) rememberFaceConsent(owner, { faceConsent: agree ? 'agreed' : 'refused' })
  return r
}

/** GET /api/attendance/me/profile — the caller's own name/location for the home greeting + menu. */
export function getMyProfile(
  /** Ask about a SAVED PROFILE rather than the active session — used when adding one, whose name is
   *  not in the JWT. Omitted everywhere else. See RequestOptions.token. */
  token?: string,
  /** Ask as this person — a screen that keeps the answer under their name (see OwnerOption). */
  options: OwnerOption = {},
) {
  const request = apiRequest<MyProfile>('/api/attendance/me/profile', token ? { token } : asOwnerOf(options))
  // The active session's answer is what the app shows from; a saved profile's (token given) is somebody else's.
  // Asked as an owner, the features are kept under that owner — the answer is theirs, whoever is active by then.
  if (!token) {
    const owner = options.asOwner ?? activeEmployeeId()
    void request.then((r) => {
      if (r.status === 200 && r.data && 'fullName' in r.data) rememberFaceConsent(owner, r.data)
      if (r.status === 200 && r.data && Array.isArray(r.data.features))
        rememberCompanyFeatures(r.data.features, options.asOwner ?? undefined)
    }).catch(() => {})
  }
  return request
}

// --- profile picture (PROFİL ŞƏKLİ) -------------------------------------------------------------
// A picture the employee chose. Kept strictly apart from the reference selfie below: nothing compares
// this to anything and it never reaches the face-match worker.

/** POST /api/attendance/me/avatar — set (or replace) my own profile picture. */
export function setMyAvatar(photoBase64: string) {
  return apiRequest<{ ok: boolean; avatarUpdatedAtUtc: string } | { error: string }>('/api/attendance/me/avatar', {
    method: 'POST',
    body: { photoBase64 },
  })
}

/** DELETE /api/attendance/me/avatar — back to initials. */
export function deleteMyAvatar() {
  return apiRequest<{ ok: boolean } | { error: string }>('/api/attendance/me/avatar', { method: 'DELETE' })
}

/**
 * GET /api/attendance/me/avatar — the picture itself, as a data URL, so it can be kept and shown with
 * no signal. 404 when there is none.
 *
 * `token` asks on behalf of a SAVED PROFILE rather than the active session — the account switcher
 * calls this once, when an account is added, so thirty faces cost thirty requests in total.
 */
export function getMyAvatar(token?: string) {
  return apiRequest<{ dataUrl: string } | { error: string }>(
    '/api/attendance/me/avatar',
    token ? { token } : {},
  )
}

/** POST /api/attendance/me/reference-photo — set the caller's own face-audit reference selfie. Used by
 * the first-login flow for temp-PIN accounts (which never took an activation selfie). */
export function setMyReferencePhoto(photoBase64: string) {
  return apiRequest<{ ok: boolean } | { error: string }>('/api/attendance/me/reference-photo', {
    method: 'POST',
    body: { photoBase64 },
  })
}

export interface MissedCheckoutStatusResp {
  /** The oldest past day left open (check-in, no check-out), or null. */
  openDay: { recordId: string; attendanceDate: string; checkInAtUtc: string } | null
  /** This calendar month's self-reports (pending/approved). */
  monthlyCount: number
  limit: number
  /** A request for the open day is already awaiting approval. */
  pending: boolean
}

/** GET /api/attendance/missed-checkout — does the caller have a forgotten-checkout day to fix, and
 * how many times have they used this path this month (for the home banner + its deterrent count). */
export function getMissedCheckoutStatus() {
  return apiRequest<MissedCheckoutStatusResp>('/api/attendance/missed-checkout')
}

/** POST /api/attendance/missed-checkout — report the time they actually left for a forgotten day. It
 * becomes a request a manager/admin approves; the employee never writes their own hours. */
export function submitMissedCheckout(recordId: string, checkOutAtUtc: string, reason: string) {
  return apiRequest<{ id: string } | { error: string }>('/api/attendance/missed-checkout', {
    method: 'POST',
    body: { recordId, checkOutAtUtc, reason },
  })
}

/** GET /api/reports/summary — aggregated totals for this employee over a date range. Employee-role
 * JWTs are forced to their own records server-side regardless of any other param, so this is the
 * same endpoint the admin reports page uses, just naturally self-scoped. */
/**
 * The signed-in person's OWN figures for the profile screen.
 *
 * Deliberately not getSummary(), which scopes by role: an admin calling it got the whole company's
 * totals rendered as their personal card — 947 days, 7,893 hours, and a banner saying 601 days absent
 * this month, which told them to ask their manager to fix an absence that was never theirs.
 */
export function getMySummary(from: string, to: string) {
  const q = new URLSearchParams({ from, to })
  return apiRequest<AttendanceReport | { error: string }>(`/api/reports/my-summary?${q}`)
}

export type { AttendanceReport }

// --- admin: view/correct another employee's raw records ------------------

/** GET /api/attendance/employee/{id} — admin/manager view of one employee's full history. */
export function getEmployeeAttendance(employeeId: string) {
  return apiRequest<AttendanceRecord[] | { error: string }>(`/api/attendance/employee/${employeeId}`)
}

/** Photo-audit: presigned MinIO URLs for a record's check-in selfie + the employee's reference selfie. */
export interface PhotoUrlResponse {
  hasPhoto: boolean
  checkInPhotoUrl: string | null
  checkInPhotoTakenAtUtc: string | null
  referencePhotoUrl: string | null
  faceMatchScore?: number | null
  faceMatchStatus?: string
}

/** GET /api/attendance/{recordId}/photo-url — short-lived (~5 min) presigned URLs for the two photos
 * so the manager/admin can eyeball them side by side. Scoped server-side by LocationScopeRules; the
 * URLs expire, so re-call each time a photo is (re)opened rather than caching them. */
export function getPhotoUrl(recordId: string) {
  return apiRequest<PhotoUrlResponse | { error: string }>(`/api/attendance/${recordId}/photo-url`)
}

export interface CheckOutPhotoUrlResponse {
  hasPhoto: boolean
  checkOutPhotoUrl: string | null
  checkOutPhotoTakenAtUtc: string | null
  referencePhotoUrl: string | null
  faceMatchScore?: number | null
  faceMatchStatus?: string
}

/** GET /api/attendance/{recordId}/checkout-photo-url — the exit selfie («çıxış selfisi») beside the reference. The
 * server opens it for any check-out whose selfie is stored, whatever the verdict, to the photo right within the
 * caller's scope, while the company has the module on; 404 NoExitPhoto where none was stored, 410 PhotoExpired past
 * the retention period. The URLs expire: ask again each time it is opened. */
export function getCheckOutPhotoUrl(recordId: string) {
  return apiRequest<CheckOutPhotoUrlResponse | { error: string }>(`/api/attendance/${recordId}/checkout-photo-url`)
}

export interface AdminAttendanceRecord {
  recordId: string
  employeeId: string
  attendanceDate: string
  checkInAtUtc: string | null
  checkOutAtUtc: string | null
  status: string
}

export interface OpenRecord {
  recordId: string
  employeeId: string
  employeeName: string
  locationName: string
  attendanceDate: string
  checkInAtUtc: string
  /** May THIS caller close it? False on a manager's own day, a fellow manager's or an admin's — the list
   *  shows every day scanned at their branches, but closing one stops at their own plain staff.
   *  Absent (an older server) reads as closable, which is what the screen assumed before. */
  closable?: boolean
  /** «Elastik qrafik» on that day: no shift end to suggest or to batch-close at — the admin types the real exit.
   *  Absent (an older server) reads as a fixed shift. */
  flexible?: boolean
}

/** GET /api/admin/attendance/open — past days with a check-in but no check-out (today excluded).
 * The nightly summary counts these as 0 hours worked until an admin sets a check-out time. */
export function getOpenRecords() {
  return apiRequest<OpenRecord[]>('/api/admin/attendance/open')
}

/**
 * POST /api/admin/attendance/close-open — close a batch of forgotten check-outs, each at the end of
 * THAT person's own shift on THAT day. Explicit ids, never "everything open": what gets written is
 * what was on the admin's screen. Returns how many were closed and how many were skipped (already
 * closed, out of scope, or dated today — a shift still running is not a forgotten check-out).
 */
/**
 * POST /api/admin/attendance/recompute?from&to — rebuild the stored day summaries for a range.
 *
 * Past days are READ from DailySummaries, not recomputed on the fly (only today is live), and the
 * nightly job only fills days it has never seen. So correcting a shift or a record changes nothing
 * anybody can see until this is run: the tabel and the reports keep showing what was computed under
 * the old, wrong hours. Admin-only, at most 92 days, and today is refused — today is still live.
 */
export function recomputeDays(from: string, to: string) {
  return apiRequest<{ days: number; employees: number; from: string; to: string } | { error: string }>(
    `/api/admin/attendance/recompute?from=${from}&to=${to}`,
    { method: 'POST' },
  )
}

/** The reason is required since 2026-10-15 — one for the batch, written into each day's audit line. */
export function closeOpenDays(recordIds: string[], reason: string) {
  // flexible: «Elastik qrafik» sessions left out — they have no shift end; each is closed by hand with its real time.
  return apiRequest<{ closed: number; skipped: number; awaiting?: number; flexible?: number } | { error: string }>(
    '/api/admin/attendance/close-open',
    { method: 'POST', body: { recordIds, reason } },
  )
}

/** PUT /api/admin/attendance/{recordId} — correct an existing record's check-in/out (either or
 * both; omitted fields are left as-is). Recomputes that date's summary immediately. Every correction
 * carries a reason since 2026-10-15 (the owner's rule) — the server refuses one without it. */
export function adminUpdateRecord(recordId: string, checkInAtUtc: string | undefined, checkOutAtUtc: string | undefined, reason: string) {
  return apiRequest<AdminAttendanceRecord | { error: string }>(`/api/admin/attendance/${recordId}`, {
    method: 'PUT',
    body: { checkInAtUtc: checkInAtUtc ?? null, checkOutAtUtc: checkOutAtUtc ?? null, reason },
  })
}

/** POST /api/admin/attendance — create a record for a day the employee never scanned at all.
 * checkInAtUtc required; 409 if a record for that (employee, date) already exists. */
export function adminCreateRecord(employeeId: string, date: string, checkInAtUtc: string, checkOutAtUtc: string | undefined, reason: string) {
  return apiRequest<AdminAttendanceRecord | { error: string }>('/api/admin/attendance', {
    method: 'POST',
    body: { employeeId, date, checkInAtUtc, checkOutAtUtc: checkOutAtUtc ?? null, reason },
  })
}

/** POST /api/admin/attendance/{recordId}/clear-checkout — undo an accidental check-out (record
 * goes back to "checked in, not out" so the employee can check out properly later). */
export function adminClearCheckout(recordId: string, reason: string) {
  return apiRequest<AdminAttendanceRecord | { error: string }>(`/api/admin/attendance/${recordId}/clear-checkout`, {
    method: 'POST',
    body: { reason },
  })
}

/**
 * DELETE /api/admin/attendance/{recordId} — remove a record entirely.
 *
 * For a PHANTOM day, which editing cannot fix: a night worker whose shift was not known to be a
 * night shift scans twice in the morning, the first scan opens a day that never happened and the
 * second closes it. That row then blocks every later scan with `AlreadyCompleted`, and any times at
 * all on that date keep the block — so the row itself has to go. Irreversible; the selfie goes with
 * it and an audit line records what was removed.
 */
export function adminDeleteRecord(recordId: string, reason: string) {
  // In the body, not the URL: the reason is free text about a person, and URLs end up in logs.
  return apiRequest<{ deleted: string } | { error: string }>(`/api/admin/attendance/${recordId}`, {
    method: 'DELETE',
    body: { reason },
  })
}

/**
 * «Saxta giriş» — void one scan whose selfie is not the person.
 *
 * It VOIDS rather than deletes: the record and its photograph stay, because that photograph is the
 * whole evidence for the action, and the day computes as Qayıb because everything that reads a day
 * skips a voided record. Reversible with `unvoidRecord`.
 */
export function voidFraudRecord(
  recordId: string,
  reason: string,
  opts: { revokeDevice?: boolean; notifyEmployee?: boolean } = {},
) {
  return apiRequest<{ voided: string; devicesRevoked: number; notified: number }>(
    `/api/admin/attendance/${recordId}/void-fraud`,
    { method: 'POST', body: {
      reason,
      revokeDevice: opts.revokeDevice ?? false,
      notifyEmployee: opts.notifyEmployee ?? true,
    } },
  )
}

export function unvoidRecord(recordId: string, reason: string) {
  return apiRequest<{ unvoided: string }>(`/api/admin/attendance/${recordId}/unvoid`, {
    method: 'POST',
    body: { reason },
  })
}

/**
 * Tell the employee their selfie did not pass, WITHOUT touching the day.
 *
 * The lighter of the two actions on a suspect photograph, and usually the right first one: most
 * «Mismatch» readings are a cap, a low sun or a dark room, and docking a day's wage over a bad
 * photograph is a worse mistake than a message that turns out to have been unnecessary. Lands in the
 * employee's in-app inbox as well as on their phone. One per person per day — the database enforces
 * it, so a second press answers AlreadyWarned rather than accusing them twice.
 */
export function sendPhotoWarning(recordId: string, message?: string) {
  // `pushTransient`: the phone has notifications on but its push service did not take this one (timeout, 5xx).
  return apiRequest<{ sent: boolean; notified: number; pushTransient?: boolean }>(
    `/api/admin/attendance/${recordId}/send-photo-warning`,
    { method: 'POST', body: { message: message?.trim() || null } },
  )
}
