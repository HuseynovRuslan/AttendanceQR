// Getting a position out of a phone browser fails in several distinct ways, and the employee can
// only fix it if we say which one. Everything here exists to turn one useless "GPS icazəsi lazımdır"
// into a specific, actionable answer.

import { isIosApp } from './host'

/** Why the browser refused a position. Maps 1:1 onto the reason codes /scan-failure accepts. */
export type GeoFailKind = 'denied' | 'unavailable' | 'timeout' | 'unsupported'

export type GeoResult =
  /** `receivedAt` — when the phone handed this fix over (ms, this phone's clock). For a `fresh`
   *  request that is when the fix was taken; an ordinary one may be up to 30 s older than that.
   *  `unrefined` — a coarse fix taken at once because it already lay inside the fence (see `accept`):
   *  the phone might have done better, it was just not asked to. */
  | { ok: true; coords: GeolocationCoordinates; receivedAt: number; unrefined?: boolean }
  | { ok: false; kind: GeoFailKind }

/** Beyond this the fix says little against a ~150 m geofence. We warn and log it; we never block. */
export const POOR_ACCURACY_METERS = 100

/**
 * Past this, the phone is not struggling — it has been told not to say. Android's «approximate
 * location» permission answers with exactly ±2000 m and iOS's «Precise Location: off» is of the same
 * order, from any spot on earth, for ever. Standing in the open changes nothing, which is why the
 * ordinary «açıq havaya çıxın» advice reads as mockery to somebody on their eighth attempt.
 */
export const APPROXIMATE_ACCURACY_METERS = 1000

/** Does this margin look like the OS blurring the fix on purpose, rather than a weak signal? */
export function looksApproximate(accuracy: number | null | undefined): boolean {
  return accuracy != null && accuracy >= APPROXIMATE_ACCURACY_METERS
}

export const FAILURE_REASON: Record<GeoFailKind, string> = {
  denied: 'GpsPermissionDenied',
  unavailable: 'GpsUnavailable',
  timeout: 'GpsTimeout',
  unsupported: 'GpsUnsupported',
}

/** Great-circle distance between two lat/lng points in metres (haversine). Mirrors the server's
 *  GeoCalculator so the scan page can pre-check the geofence before the QR is even scanned. */
export function distanceMeters(lat1: number, lng1: number, lat2: number, lng2: number): number {
  const R = 6_371_000
  const toRad = (d: number) => (d * Math.PI) / 180
  const dLat = toRad(lat2 - lat1)
  const dLng = toRad(lng2 - lng1)
  const a =
    Math.sin(dLat / 2) ** 2 +
    Math.cos(toRad(lat1)) * Math.cos(toRad(lat2)) * Math.sin(dLng / 2) ** 2
  return 2 * R * Math.asin(Math.min(1, Math.sqrt(a)))
}

export type Platform = 'ios' | 'android' | 'other'

export function platform(): Platform {
  const ua = navigator.userAgent
  // iPadOS 13+ claims to be a Mac; the touch-point count is what gives it away.
  if (/iPhone|iPad|iPod/.test(ua) || (/Macintosh/.test(ua) && navigator.maxTouchPoints > 1)) return 'ios'
  if (/Android/.test(ua)) return 'android'
  return 'other'
}

/**
 * The site-level permission, when the browser will tell us. Chrome answers reliably. Safari does not
 * implement the 'geolocation' name at all, so iOS always lands on 'unknown' — which is exactly why
 * the help screen walks iPhone users through every layer instead of guessing one.
 */
export async function permissionState(): Promise<'granted' | 'denied' | 'prompt' | 'unknown'> {
  try {
    // Bounded: the first checklist waits for this answer before it asks for a position, and a browser
    // that never gives one must not hold the scan up. «Unknown» simply asks the ordinary way.
    const status = await Promise.race([
      navigator.permissions?.query({ name: 'geolocation' as PermissionName }),
      new Promise<null>((resolve) => setTimeout(() => resolve(null), PERMISSION_ANSWER_MS)),
    ])
    return status?.state ?? 'unknown'
  } catch {
    return 'unknown'
  }
}

/** How long a browser may think about «what is the permission?» before it counts as not saying. */
export const PERMISSION_ANSWER_MS = 500

/** The coarse attempt's own time limit, and ours on top of it. */
const NETWORK_FIX_MS = 8_000
const NETWORK_FIX_GRACE_MS = 2_000

function once(options: PositionOptions): Promise<GeolocationPosition> {
  return new Promise((resolve, reject) => {
    // The browser's own timeout does not run while a permission question is on screen, and some phones
    // never call back at all. Without a clock of our own that is a promise that never settles — and a
    // scan screen that waits on it for ever.
    const timer = setTimeout(() => reject({ code: 3 }), (options.timeout ?? NETWORK_FIX_MS) + NETWORK_FIX_GRACE_MS)
    navigator.geolocation.getCurrentPosition(
      (pos) => { clearTimeout(timer); resolve(pos) },
      (err) => { clearTimeout(timer); reject(err) },
      options,
    )
  })
}

/**
 * Ask for a position, patiently.
 *
 * The first version gave the satellites 12 seconds and then fell back to a coarse network fix for 8
 * more. Both numbers were wrong for the people who actually fail this, and Dədə Qorqud Parkı proved
 * it: one worker there logged five "GPS siqnal tapmadı" in a row, having granted the permission two
 * refusals earlier — so his phone had no cached fix at all and was doing a genuine cold start, under
 * trees, on a phone with no data. A cold start takes thirty to sixty seconds. Twelve is not a timeout,
 * it is a coin toss.
 *
 * Worse, the fallback that existed for exactly this case could not run for exactly these people: a
 * coarse position is a NETWORK position, computed from nearby Wi-Fi and cell IDs by a service on the
 * internet. A phone with no data plan cannot obtain one. The safety net was missing under the only
 * people who fall.
 *
 * So it watches instead of asking once. A good fix ends the wait at once; a coarse one is held for
 * a few seconds while the phone refines it (see REFINE_MS) and used if nothing better comes — accuracy
 * is still only ever a warning here, never a block. The coarse attempt still runs at the end for
 * anyone who got nothing at all and does have data. `onCountdown` lets the screen show the seconds
 * rather than looking frozen: a wait nobody can see is a wait people abandon.
 */
const COLD_FIX_BUDGET_MS = 45_000

/**
 * The longest getPosition can take, whatever the phone does: the watch, then the coarse attempt.
 *
 * Anything that gives up on a position must give up AFTER this. The scan screen took its checklist
 * down after 25 seconds — right in July, when the whole wait was twenty — and nobody moved that number
 * when this budget grew in August. From then on a phone with a slow or silent GPS showed an EMPTY
 * screen from the 25th second to the 53rd, under «Bu gün hələ giriş etməmisiniz»: two people stood in
 * front of it on 03.12.2026 and reported that the camera does not open.
 */
export const POSITION_BUDGET_MS = COLD_FIX_BUDGET_MS + NETWORK_FIX_MS + NETWORK_FIX_GRACE_MS

/**
 * How long to keep listening after a COARSE first fix, for the phone to refine it.
 *
 * Taking the first fix was right for the person it was written for — a cold start under trees, where
 * anything at all beats nothing. It was wrong for everybody whose phone answers instantly with a
 * cell-tower estimate: that answer arrives in under a second, is typically ±300–2000 m, and is the
 * SAME point every time, because the tower does not move. Against a 150 m fence it is a certain
 * rejection, and «Yenidən skan et» only fetches it again. A worker at Qafur Məmmədov Parkı
 * was refused twenty times in ninety minutes from one identical point 699 m away, his phone reporting
 * ±2000 m — then got in from 6 m once the satellites had locked. Across the company since 6 September,
 * 200 of 430 «uzaqdasınız» refusals were somebody stuck on one point like that, and on nineteen of the
 * twenty largest clusters the phone itself had reported the coarse accuracy that day.
 *
 * This never sends a worse position than before: a good fix still ends the wait immediately, and when
 * nothing better arrives the coarse one is used exactly as it was. Nor is it the accuracy allowance
 * turned down on 5 September — the server's fence is untouched; the phone is only given the seconds
 * it needs to tell the truth.
 */
export const REFINE_MS = 15_000

/** How old a fix the phone may answer an ordinary request with. */
export const POSITION_MAX_AGE_MS = 30_000

export interface Fence {
  latitude: number
  longitude: number
  radiusMeters: number
}

/**
 * Is this fix already inside the fence the server will judge it by? The same test the server makes:
 * the point against the radius, the margin not counted.
 *
 * A fix the phone has blurred on purpose (±1000 m and up, see looksApproximate) is never called
 * inside. The owner's decision of 03.12.2026 — do not wait for a better fix when this one is inside —
 * was made for a weak signal, where the point can be a few hundred metres out. «Təxmini məkan» can
 * put a phone kilometres away on top of a branch, so that one still gets the full REFINE_MS.
 */
export function insideFence(coords: GeolocationCoordinates, fence: Fence): boolean {
  return !looksApproximate(coords.accuracy)
    && distanceMeters(coords.latitude, coords.longitude, fence.latitude, fence.longitude) <= fence.radiusMeters
}

/** Answers «is this coarse fix already good enough?» */
export type AcceptFix = (coords: GeolocationCoordinates) => boolean

/**
 * `fresh`: do not answer from the phone's memory — take a new fix. For a request made ahead of time
 * (see firstPosition), where the point is to have a position that is new when it is needed.
 *
 * `accept`: a coarse fix this says yes to ends the wait at once. Waiting out REFINE_MS exists to save
 * people from a refusal; somebody whose point is already inside the fence has none coming, and on an
 * old phone indoors the fifteen seconds bought nothing, twice a scan. A promise, because the fence is
 * asked of the server in parallel: a fix that arrives first is held and judged when the answer comes.
 */
export async function getPosition(
  onCountdown?: (secondsLeft: number) => void,
  options: { fresh?: boolean; accept?: Promise<AcceptFix | null>; signal?: AbortSignal } = {},
): Promise<GeoResult> {
  if (!navigator.geolocation) return { ok: false, kind: 'unsupported' }
  // Nobody is waiting any more (the screen was closed): no watch is started. See `signal` below.
  if (options.signal?.aborted) return { ok: false, kind: 'unavailable' }

  let receivedAt = 0
  let unrefined = false
  const watched = await new Promise<GeolocationPosition | GeolocationPositionError | null>((resolve) => {
    let settled = false
    // The most accurate fix seen so far — held, not returned, while it is too coarse to judge a fence.
    let best: GeolocationPosition | null = null
    let accept: AcceptFix | null = null
    let refine: ReturnType<typeof setTimeout> | undefined
    const acceptBest = (): boolean => {
      if (settled || !best || !accept?.(best.coords)) return false
      unrefined = true
      finish(best)
      return true
    }
    const finish = (v: GeolocationPosition | GeolocationPositionError | null) => {
      if (settled) return
      settled = true
      navigator.geolocation.clearWatch(id)
      clearInterval(tick)
      clearTimeout(deadline)
      clearTimeout(refine)
      options.signal?.removeEventListener('abort', stop)
      resolve(v)
    }
    // `signal`: the screen that asked has gone. The watch is let go at once with whatever it has — it used to run
    // on for up to 55 s after the scan screen closed, satellites on, and to overlap the next screen's own request
    // (audit 03.12.2026, P2-16).
    const stop = () => finish(best)
    options.signal?.addEventListener('abort', stop, { once: true })

    const id = navigator.geolocation.watchPosition(
      (pos) => {
        const current = !best || pos.coords.accuracy < best.coords.accuracy ? pos : best
        // Our own clock, not pos.timestamp: some older Android phones stamp a fix with the GPS
        // chip's idea of the time, which can be hours out.
        if (current !== best) receivedAt = Date.now()
        best = current
        if (current.coords.accuracy <= POOR_ACCURACY_METERS) return finish(current)
        if (acceptBest()) return
        // Coarse: give the phone a little longer to refine it — started once, by the first coarse fix,
        // so a stream of coarse updates cannot keep pushing the answer further away.
        if (refine === undefined) refine = setTimeout(() => finish(best), REFINE_MS)
      },
      // A hard refusal is final and there is nothing to wait for; anything else may still resolve
      // itself when a satellite comes into view, so the watch stays open until the budget runs out.
      (err) => { if (err.code === 1) finish(err) },
      { enableHighAccuracy: true, timeout: COLD_FIX_BUDGET_MS, maximumAge: options.fresh ? 0 : POSITION_MAX_AGE_MS },
    )

    const startedAt = Date.now()
    const tick = setInterval(() => {
      const left = Math.ceil((COLD_FIX_BUDGET_MS - (Date.now() - startedAt)) / 1000)
      onCountdown?.(Math.max(0, left))
    }, 1000)
    onCountdown?.(COLD_FIX_BUDGET_MS / 1000)

    // The overall budget still wins: a coarse fix first seen at 40 s is returned at 45, not at 55.
    const deadline = setTimeout(() => finish(best), COLD_FIX_BUDGET_MS)

    // The fence, when it is known: a coarse fix may have been waiting for it.
    options.accept?.then(
      (fn) => {
        accept = fn
        acceptBest()
      },
      () => { /* not known — the wait is what it always was */ },
    )
  })

  if (watched && 'coords' in watched)
    return { ok: true, coords: watched.coords, receivedAt, ...(unrefined ? { unrefined: true } : {}) }
  if (watched && 'code' in watched && watched.code === 1) return { ok: false, kind: 'denied' }
  // Stopped from outside with nothing found: not the network fallback either — nobody would read its answer.
  if (options.signal?.aborted) return { ok: false, kind: 'unavailable' }

  // Nothing from the sky. A network position needs the internet, so this is the branch that helps
  // somebody with data and cannot help somebody without it.
  onCountdown?.(0)
  try {
    const pos = await once({ enableHighAccuracy: false, timeout: NETWORK_FIX_MS, maximumAge: 120_000 })
    // This one may be two minutes old by the phone's own account, so it is never called new.
    return { ok: true, coords: pos.coords, receivedAt: 0 }
  } catch (err) {
    const code = (err as GeolocationPositionError)?.code
    if (code === 1) return { ok: false, kind: 'denied' }
    // iOS reports a hard "denied" as POSITION_UNAVAILABLE often enough that the error code alone
    // isn't trustworthy — if the browser will state the permission outright, believe it instead.
    if ((await permissionState()) === 'denied') return { ok: false, kind: 'denied' }
    return { ok: false, kind: code === 3 ? 'timeout' : 'unavailable' }
  }
}

/**
 * The first of several position requests to SUCCEED — and when none does, what the last one in the
 * list said.
 *
 * The scan screen asks for a new fix while the selfie is being taken, so that «Yoxlanılır…» does not
 * begin with a second wait for the satellites (on a phone that only ever gets a coarse fix that wait
 * was the full REFINE_MS, every scan). When the check-in is ready to send, that request is raced
 * with the ordinary one: whichever has a position first is used, so this can only ever be as fast as
 * asking once, the way it used to. The ordinary request goes LAST in the list — its refusal is the
 * one the employee is shown, exactly as before.
 */
export function firstPosition(attempts: Promise<GeoResult>[]): Promise<GeoResult> {
  return new Promise((resolve) => {
    if (attempts.length === 0) return resolve({ ok: false, kind: 'unavailable' })
    let pending = attempts.length
    let last: GeoResult = { ok: false, kind: 'unavailable' }
    attempts.forEach((attempt, index) => {
      const settle = (result: GeoResult) => {
        if (result.ok) return resolve(result)
        if (index === attempts.length - 1) last = result
        if (--pending === 0) resolve(last)
      }
      // getPosition never rejects; a caller's own promise might.
      attempt.then(settle, () => settle({ ok: false, kind: 'unavailable' }))
    })
  })
}

/**
 * Words people type instead of a place.
 *
 * Production holds «Obyektdeyem», «Obyektdəyəm», «Obyekt deyem» and «Obyektdeyem» — four spellings
 * of "I am at the site", which answers the question "where" with the fact that they are somewhere.
 * 17 of 118 visits carry one of these or nothing at all.
 *
 * Matching strips everything but letters, so spacing and punctuation cannot dodge it, and the list
 * is of WHOLE labels rather than substrings: «Obyekt 4» is a real answer and must survive.
 */
const JUNK_LABELS = new Set([
  'obyekt', 'obyektde', 'obyektdə', 'obyektdeyem', 'obyektdəyəm', 'obyekdeyem', 'obyekdəyəm',
  'burdayam', 'buradayam', 'yerindeyem', 'yerindəyəm', 'yerdeyem', 'yerdəyəm',
  'isdeyem', 'işdəyəm', 'isdəyəm', 'catdim', 'çatdım', 'geldim', 'gəldim',
  'erazideyem', 'ərazidəyəm', 'sahedeyem', 'sahədəyəm',
])

export function isJunkTargetLabel(text: string | null | undefined): boolean {
  if (!text) return true
  const clean = text.toLocaleLowerCase('az').replace(/[^a-zəıöğşüçğ]/g, '')
  return clean.length === 0 || JUNK_LABELS.has(clean)
}

/**
 * A GPS point turned into an address a person would recognise.
 *
 * ⚠️ THIS SENDS THE EMPLOYEE'S EXACT POSITION TO A THIRD PARTY (openstreetmap.org). Everywhere else
 * in this product their coordinates go only to our own server; map TILES come from outside, but a
 * tile request does not carry where the person is standing and this does. It is therefore called in
 * exactly one place — when the worker says the branch list does not contain where they are — and
 * never for a visit at one of the company's own branches, where the branch name is the better answer
 * anyway.
 *
 * Nominatim is free and needs no key, and asks in return that it not be queried systematically. At
 * this volume (a handful of ad-hoc visits a day) that holds; it must never be moved onto the scan
 * path, which runs hundreds of times a morning.
 *
 * Fails to null, quickly. A worker standing in the rain must not wait on somebody else's server:
 * past the timeout they simply type it themselves, which is what they did before this existed.
 *
 * The iPhone app never asks: the owner decided that a position leaves it for our own server only (26.12.2026).
 */
export async function reverseGeocode(lat: number, lng: number): Promise<string | null> {
  if (isIosApp()) return null
  const abort = new AbortController()
  const timer = setTimeout(() => abort.abort(), 3500)
  try {
    const res = await fetch(
      `https://nominatim.openstreetmap.org/reverse?format=json&lat=${lat}&lon=${lng}&accept-language=az`,
      { signal: abort.signal, headers: { Accept: 'application/json' } },
    )
    if (!res.ok) return null
    const data = await res.json() as { address?: Record<string, string>; display_name?: string }
    const a = data.address
    if (!a) return data.display_name?.split(',').slice(0, 2).join(', ').trim() || null

    // A settlement name is what people here actually say — «Pirşağı», «Maştağa», «Bilgəh» — and a
    // street alone is ambiguous across a city with repeated street names.
    const settlement = a.village || a.town || a.suburb || a.hamlet
    const road = a.road || a.pedestrian
    const district = a.city_district || a.district || a.county

    if (settlement && road) return `${settlement}, ${road}`
    if (settlement) return /qəs|qes/i.test(settlement) ? settlement : `${settlement} qəs.`
    if (district && road) return `${district}, ${road}`
    return district || road || data.display_name?.split(',').slice(0, 2).join(', ').trim() || null
  } catch {
    return null
  } finally {
    clearTimeout(timer)
  }
}
