// «Sahə ziyarəti» on the phone: what each answer means, what the person is told, and the loop that sends what the
// queue (siteVisitQueue) holds. The rules here are plain functions so they can be tested without a browser.

import { apiRequest, getToken, isOwnerUnavailable } from '../api/client'
import { RECORD_TIMEOUT_MS, type SiteVisit, type SiteVisitBody, type SiteVisitStatus } from '../api/siteVisits'
import { decodeJwt } from './jwt'
import { listProfiles } from './profiles'
import { allVisits, dropVisit, saveVisit, type QueuedVisit } from './siteVisitQueue'
import { withQueueLock } from './queueLock'

/**
 * POST /api/site-visits AS THE VISIT'S OWNER — the request api/siteVisits' recordSiteVisit makes, sent `asOwner`: the
 * token is chosen as it leaves (api/client), the owner's own or none at all. Throws OwnerUnavailableError, having sent
 * nothing, when the phone holds no token for them; the caller keeps the visit. Used by the live send and by the queue,
 * so neither can send a visit with whichever account happens to be active when the request goes out.
 */
export function sendVisitAs(owner: string, body: SiteVisitBody) {
  return apiRequest<SiteVisit | { error: string }>('/api/site-visits', {
    method: 'POST',
    body,
    timeoutMs: RECORD_TIMEOUT_MS,
    // A visit row with no owner (an old or damaged row) becomes '', which api/client refuses like an absent owner.
    // `undefined` would mean "the active session" there, and the visit would go in whoever's name is signed in now.
    asOwner: owner || '',
  })
}

/** The note's limit — the server's SiteVisitRules.NoteMax. */
export const NOTE_MAX = 500

/** The server flags a position worse than this (SiteVisitRules.AccuracyLimitMeters); the app says so beforehand. */
export const ACCURACY_LIMIT_METERS = 100

/** One word per state, for the person who made the visit. */
export const STATUS_LABEL: Record<SiteVisitStatus, string> = {
  Verified: 'Təsdiqləndi',
  Approved: 'Rəhbər təsdiqlədi',
  Pending: 'Üz yoxlanılır',
  NeedsReview: 'Rəhbər baxacaq',
  Rejected: 'Rədd edildi',
}

const REFUSAL_TEXT: Record<string, string> = {
  MockLocation: 'Telefonda saxta GPS tətbiqi işləyir. Onu söndürün və yenidən cəhd edin.',
  FaceMismatch: 'Şəkil sizin əsas şəklinizlə uyğun gəlmədi. Üzünüz aydın görünsün və yenidən çəkin.',
  NoFace: 'Şəkildə üz görünmür. Kameraya düz baxın və yenidən çəkin.',
  MultiFace: 'Şəkildə bir neçə üz var. Yalnız siz görünün və yenidən çəkin.',
  PhotoRequired: 'Şəkil çatmadı. Yenidən çəkin.',
  PhotoInvalid: 'Şəkil oxunmadı. Yenidən çəkin.',
  PhotoTooLarge: 'Şəkil çox böyükdür. Yenidən çəkin.',
  PhotoExempt: 'Hesabınızda şəkil tələb olunmur, ona görə ziyarət qeyd etmək olmur. Rəhbərinizə müraciət edin.',
  LocationInvalid: 'Telefon düzgün yer göndərmədi. GPS-i yoxlayın və yenidən cəhd edin.',
  NoteTooLong: `Qeyd çox uzundur — ${NOTE_MAX} simvoldan az yazın.`,
  FeatureDisabled: 'Ziyarət qeydi şirkətiniz üçün aktiv deyil.',
  Forbidden: 'Hesabınız aktiv deyil. Rəhbərinizə müraciət edin.',
}

/** What the person is told about a refusal. */
export function refusalText(code: string | null | undefined): string {
  return (code && REFUSAL_TEXT[code]) || 'Ziyarət qeyd olunmadı. Yenidən cəhd edin.'
}

/** A refusal fixed on the spot by taking another selfie. */
export function isRetake(code: string | null | undefined): boolean {
  return code === 'FaceMismatch' || code === 'NoFace' || code === 'MultiFace'
    || code === 'PhotoRequired' || code === 'PhotoInvalid' || code === 'PhotoTooLarge'
}

export function errorOf(data: unknown): string | undefined {
  return data && typeof data === 'object' && 'error' in data && typeof (data as { error: unknown }).error === 'string'
    ? (data as { error: string }).error
    : undefined
}

/**
 * What one answer to a send means for the visit.
 * - sent: the server has it (a resend of one it already had answers 200 with that one).
 * - refused: it never will — kept on the phone and shown, until the person closes it.
 * - retry: later — the line, the server or a switched-off module; tried again less and less often.
 * - wait: the account's session ended; untouched until that person signs in again.
 *
 * A refusal is never retried: a queue that kept resending a 403 was a storm of thousands of requests once.
 */
export type SendAnswer = 'sent' | 'refused' | 'retry' | 'wait'

export function classifyAnswer(status: number, data: unknown): SendAnswer {
  if (status === 200 || status === 201) return 'sent'
  if (status === 401) return 'wait'
  if (status === 403 && errorOf(data) === 'FeatureDisabled') return 'retry'
  if (status === 408 || status === 425 || status === 429 || status >= 500) return 'retry'
  if (status >= 400 && status < 500) return 'refused'
  return 'retry'
}

const RETRY_STEPS_MS = [60_000, 5 * 60_000, 15 * 60_000, 60 * 60_000]

/** How long after its n-th unanswered send a visit is tried again: 1 min, 5 min, 15 min, then hourly. */
export function retryDelayMs(attempts: number): number {
  return RETRY_STEPS_MS[Math.min(Math.max(attempts, 1), RETRY_STEPS_MS.length) - 1]
}

export function newVisitId(): string {
  return typeof crypto !== 'undefined' && 'randomUUID' in crypto
    ? crypto.randomUUID()
    : 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, (c) => {
      const r = (Math.random() * 16) | 0
      return (c === 'x' ? r : (r & 0x3) | 0x8).toString(16)
    })
}

/**
 * How long a visit stays on the phone once nobody here can send it — its account signed out and no longer saved on the
 * phone. The scan queue's thirty days (offlineQueue's MAX_QUEUED_AGE_MS). Past it the visit is dropped: a shared crew
 * phone must not keep another person's selfie and position for good, and nobody on it can see or send that visit. While
 * the account is still on the phone a visit is never dropped by age — it is that person's, shown to them, and sent.
 */
export const ABANDONED_AFTER_MS = 30 * 24 * 60 * 60 * 1000

/** A visit whose account is not among those on this phone (<paramref name="here"/>: the signed-in one and the saved
 * ones) and that was made more than ABANDONED_AFTER_MS ago. */
export function isAbandoned(visit: Pick<QueuedVisit, 'employeeId' | 'queuedAtMs'>, here: ReadonlySet<string>, nowMs: number): boolean {
  return !here.has(visit.employeeId) && nowMs - visit.queuedAtMs > ABANDONED_AFTER_MS
}

/** A visit made now that could not be sent now: on the phone, due at once. */
export function queued(employeeId: string, body: QueuedVisit['body'], nowMs = Date.now()): QueuedVisit {
  return { employeeId, body: { ...body, offline: true }, queuedAtMs: nowMs, attempts: 0, nextAttemptAtMs: nowMs }
}

let running: Promise<void> | null = null

/** Send whatever is due. One pass at a time; a second call while one runs joins it. */
export function syncSiteVisits(): Promise<void> {
  running ??= withQueueLock('visits', drain).finally(() => {
    running = null
  })
  return running
}

async function drain(): Promise<void> {
  const active = getToken()
  if (!active) return
  const me = decodeJwt(active)?.sub ?? null
  const queue = await allVisits()
  if (queue.length === 0) return
  // Each visit goes as the account that made it: the one signed in, or another one saved on this phone. A visit of an
  // account that is not here waits — it is never sent in somebody else's name. Which token goes is decided per visit,
  // as it is sent (sendVisitAs): a switch in the middle of this pass cannot send the next visit with the new account's.
  const saved = listProfiles().map((p) => p.employeeId)
  const here = new Set<string>(me ? [me, ...saved] : saved)
  for (const visit of queue) {
    if (isAbandoned(visit, here, Date.now())) {
      await dropVisit(visit.body.clientVisitId).catch(() => {})
      continue
    }
    if (visit.refused || visit.nextAttemptAtMs > Date.now()) continue
    let answer: SendAnswer
    let code: string | undefined
    try {
      const r = await sendVisitAs(visit.employeeId, { ...visit.body, offline: true })
      answer = classifyAnswer(r.status, r.data)
      code = errorOf(r.data)
    } catch (err) {
      // Nothing was sent — nobody on this phone can speak for this visit's account now. It waits, untouched (no
      // attempt counted), for that person to be here again; the others still go.
      if (isOwnerUnavailable(err)) continue
      // No answer at all: the line is down, and the rest would only wait out the same timeout one by one.
      await later(visit)
      return
    }
    if (answer === 'sent') await dropVisit(visit.body.clientVisitId).catch(() => {})
    else if (answer === 'refused') await saveVisit({ ...visit, refused: { code: code ?? 'Refused', atMs: Date.now() } }).catch(() => {})
    else if (answer === 'retry') await later(visit)
  }
}

function later(visit: QueuedVisit): Promise<void> {
  const attempts = visit.attempts + 1
  return saveVisit({ ...visit, attempts, nextAttemptAtMs: Date.now() + retryDelayMs(attempts) }).catch(() => {})
}

/** Send on load, when the line comes back, when the app comes to the front, and once a minute. Returns the stop. */
export function startSiteVisitSync(): () => void {
  const run = () => void syncSiteVisits()
  const onVisible = () => {
    if (document.visibilityState === 'visible') run()
  }
  run()
  window.addEventListener('online', run)
  document.addEventListener('visibilitychange', onVisible)
  const heartbeat = window.setInterval(run, 60_000)
  return () => {
    window.removeEventListener('online', run)
    document.removeEventListener('visibilitychange', onVisible)
    window.clearInterval(heartbeat)
  }
}
