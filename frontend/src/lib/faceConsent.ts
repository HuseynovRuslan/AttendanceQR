import type { KeyValueStore } from './qrless'
import { isIosApp } from './host'

/**
 * «May my selfies be compared by the face service?» — the employee's own answer, as this phone last heard it.
 *
 * The server holds the answer and the rule (FaceConsent.cs); /me/profile brings it, per account. Here it only decides
 * whether the iPhone app ASKS, before the first selfie (components/FaceConsentGate). So an unknown answer never asks and
 * never blocks: with no signal, on an older server, on a phone that has not heard yet, the scan goes on, and the server
 * compares nothing from the iPhone app without an agreement anyway.
 */

/**
 * The version of the text in components/FaceConsentCard. Raised together with the server's FaceConsent.CurrentText when
 * the text changes in what it promises. An app that carries another version than the server asks for does not ask: its
 * agreement would be to the wrong text.
 */
export const FACE_CONSENT_TEXT = 1

export type FaceConsentAnswer = 'agreed' | 'refused' | 'none'

/** What of the profile this needs. All absent on an older server. */
export interface FaceConsentFacts {
  faceConsent?: FaceConsentAnswer
  faceConsentText?: number
  photoRequired?: boolean
}

const key = (employeeId: string) => `attendanceqr.faceConsent.${employeeId}`
const ASK = 'ask'

function browserStore(): KeyValueStore | null {
  try {
    return typeof localStorage === 'undefined' ? null : localStorage
  } catch {
    return null
  }
}

/** Is there a question to put to this person: no answer yet, to the text we carry, and a selfie is asked of them at all. */
function unanswered(me: FaceConsentFacts): boolean {
  return me.faceConsent === 'none' && me.faceConsentText === FACE_CONSENT_TEXT && me.photoRequired !== false
}

export function rememberFaceConsent(employeeId: string | null, me: FaceConsentFacts, store: KeyValueStore | null = browserStore()): void {
  if (!employeeId || !store) return
  try {
    store.setItem(key(employeeId), unanswered(me) ? ASK : '')
  } catch {
    // Storage full or blocked: not known, so not asked; the next profile tries again.
  }
}

/**
 * Put the question now? Only in the iPhone app — the web and Android are as they were — only when the server has said
 * this person has not answered, and not without a connection: an answer that cannot be sent is asked for twice.
 */
export function shouldAskFaceConsent(employeeId: string | null, store: KeyValueStore | null = browserStore()): boolean {
  if (!employeeId || !store || !isIosApp() || navigator.onLine === false) return false
  try {
    return store.getItem(key(employeeId)) === ASK
  } catch {
    return false
  }
}
