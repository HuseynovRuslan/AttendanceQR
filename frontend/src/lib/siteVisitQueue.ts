// The phone's own copy of every site visit that has not reached the server yet — made with no connection, or sent
// and never answered. Its own IndexedDB database, apart from the scan queue (qrlog-offline): neither can break the
// other, and a visit is never mistaken for a check-in.
//
// A visit leaves this queue when the server has it, or when the person dismisses one the server refused. It is not
// dropped by age while its account is on the phone: the server still takes an old one (with its own clock, flagged),
// and the selfie and the position are the person's proof of a visit they made. Only a visit nobody here can send — its
// account signed out and no longer saved on the phone — goes after thirty days (siteVisits.isAbandoned), so a shared
// phone does not keep another person's selfie for good.

import type { SiteVisitBody } from '../api/siteVisits'

const DB_NAME = 'qrlog-visits'
const STORE = 'visits'
const VERSION = 1

/** Fired on the window whenever the queue changes, so a screen showing it can refresh. */
export const VISITS_CHANGED = 'qrlog:visits-changed'

/** One visit waiting on this phone. */
export interface QueuedVisit {
  /** Whose visit — from the session at the moment it was made. It is only ever sent as this person. */
  employeeId: string
  body: SiteVisitBody
  queuedAtMs: number
  /** Sends tried and not answered (network, timeout, server trouble). */
  attempts: number
  /** Not tried again before this moment. */
  nextAttemptAtMs: number
  /** The server refused it for good: kept and shown, so it is never lost in silence, until the person closes it. */
  refused?: { code: string; atMs: number }
}

/** How long opening the database may take before the caller is told it could not (an engine that never answers). */
const OPEN_DB_MS = 10_000

function openDb(): Promise<IDBDatabase> {
  return new Promise((resolve, reject) => {
    if (typeof indexedDB === 'undefined') {
      reject(new DOMException('No IndexedDB here.', 'NotSupportedError'))
      return
    }
    const req = indexedDB.open(DB_NAME, VERSION)
    let late = false
    const timer = setTimeout(() => {
      late = true
      reject(new DOMException('The visit queue did not open in time.', 'TimeoutError'))
    }, OPEN_DB_MS)
    req.onupgradeneeded = () => {
      if (!req.result.objectStoreNames.contains(STORE)) {
        req.result.createObjectStore(STORE, { keyPath: 'body.clientVisitId' })
      }
    }
    req.onsuccess = () => {
      clearTimeout(timer)
      if (late) req.result.close()
      else resolve(req.result)
    }
    req.onerror = () => {
      clearTimeout(timer)
      reject(req.error)
    }
  })
}

function notifyChanged() {
  if (typeof window !== 'undefined') window.dispatchEvent(new Event(VISITS_CHANGED))
}

async function write(run: (store: IDBObjectStore) => void): Promise<void> {
  const db = await openDb()
  try {
    await new Promise<void>((resolve, reject) => {
      const tx = db.transaction(STORE, 'readwrite')
      run(tx.objectStore(STORE))
      tx.oncomplete = () => resolve()
      tx.onerror = () => reject(tx.error)
      // A write the engine aborts (a full phone) fires abort, not always error: listened for, or it waits for good.
      tx.onabort = () => reject(tx.error ?? new DOMException('The transaction was aborted.', 'AbortError'))
    })
  } finally {
    db.close()
  }
  notifyChanged()
}

/** Keep a visit on the phone. Throws when the phone cannot store it — the caller must then say so, not «saved». */
export function saveVisit(visit: QueuedVisit): Promise<void> {
  return write((store) => store.put(visit))
}

/** Forget one: sent, or a refusal the person has read and closed. */
export function dropVisit(clientVisitId: string): Promise<void> {
  return write((store) => store.delete(clientVisitId))
}

/** Every visit on this phone, oldest first. Empty when the phone has no IndexedDB or it will not open. */
export async function allVisits(): Promise<QueuedVisit[]> {
  let db: IDBDatabase
  try {
    db = await openDb()
  } catch {
    return []
  }
  try {
    const items = await new Promise<QueuedVisit[]>((resolve, reject) => {
      const req = db.transaction(STORE, 'readonly').objectStore(STORE).getAll()
      req.onsuccess = () => resolve(req.result as QueuedVisit[])
      req.onerror = () => reject(req.error)
    })
    return items.sort((a, b) => a.queuedAtMs - b.queuedAtMs)
  } catch {
    return []
  } finally {
    db.close()
  }
}

/** This person's visits on this phone — never another account's. */
export async function visitsOf(employeeId: string | null): Promise<QueuedVisit[]> {
  if (!employeeId) return []
  return (await allVisits()).filter((v) => v.employeeId === employeeId)
}
