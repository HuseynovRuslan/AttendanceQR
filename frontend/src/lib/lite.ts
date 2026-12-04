/**
 * «Yüngül rejim» — the same screens, drawn the cheap way, on a phone that cannot afford the dear one.
 *
 * The employee screens are frosted glass: translucent cards that blur whatever is behind them, soft
 * glows, a pulsing dot. On a recent phone that costs nothing anybody notices. On the phones new
 * staff often arrive with — two or three gigabytes of memory, a graphics chip from 2016 — every
 * blurred surface is redrawn by hand each time something behind it moves, and behind the scan screen
 * there is a live camera picture that moves thirty times a second. That is the screen people
 * describe as «donur».
 *
 * On such a phone the blur, the glows and the endless animations are switched off (index.css,
 * `html.lite`). Nothing is removed or moved: a card that was 90 % opaque over a blur is 90 % opaque
 * over no blur. What is functional stays — the capture ring still fills, the spinner still spins.
 *
 * Deciding by the phone, not by asking: nobody at a poster at 08:00 opens a settings screen. Android
 * only — an iPhone draws a blur without trouble, and reports 4 cores whatever it is:
 *  - Android 8 and older (Chrome no longer says it in the user agent — see androidFacts);
 *  - `deviceMemory` of 2 GB or less (a 3 GB phone reports 2);
 *  - four processor cores or fewer.
 * `localStorage['attendanceqr.lite']` = '1' or '0' overrides it either way, for support and testing.
 */

const KEY = 'attendanceqr.lite'
/** The last Android version that is an old phone whatever its memory and processor say. */
const OLD_ANDROID = 8

function forced(): '1' | '0' | null {
  try {
    const value = localStorage.getItem(KEY)
    return value === '1' || value === '0' ? value : null
  } catch {
    return null // no storage — decide by the hardware
  }
}

export function isLowEndDevice(): boolean {
  const byHand = forced()
  if (byHand) return byHand === '1'
  try {
    const android = /Android (\d+)/.exec(navigator.userAgent)
    if (!android) return false
    if (Number(android[1]) <= OLD_ANDROID) return true
    const memory = (navigator as unknown as { deviceMemory?: number }).deviceMemory
    if (typeof memory === 'number' && memory <= 2) return true
    const cores = navigator.hardwareConcurrency
    return typeof cores === 'number' && cores > 0 && cores <= 4
  } catch {
    return false
  }
}

export interface AndroidFacts { version: number | null; model: string | null }

/**
 * The phone's real Android version and model, where the browser will tell.
 *
 * Chrome stopped putting them in the user agent (110, 2023): every Android phone introduces itself as
 * «Android 10; K», an Android 7 one included, and the first report sent from a real phone (03.12.2026)
 * read exactly that. The truth is given only to a page that asks, and only as a promise. Where it
 * cannot be asked — the app's WebView, Samsung Internet, Firefox — the user agent is as it always was.
 */
export async function androidFacts(): Promise<AndroidFacts> {
  try {
    const hints = (navigator as unknown as {
      userAgentData?: {
        platform?: string
        getHighEntropyValues?: (names: string[]) => Promise<{ platformVersion?: string; model?: string }>
      }
    }).userAgentData
    if (hints?.platform !== 'Android' || !hints.getHighEntropyValues) return { version: null, model: null }
    const told = await hints.getHighEntropyValues(['platformVersion', 'model'])
    const major = Number.parseInt(told.platformVersion ?? '', 10)
    return { version: major > 0 ? major : null, model: told.model?.trim() || null }
  } catch {
    return { version: null, model: null }
  }
}

/**
 * The phone's model and OS version for the anonymous scan and error reports, as far as anything will say: Chrome's
 * client hints, else the user agent — which in the app's WebView still names the model, and in Chrome says «K» for
 * every phone (dropped, as no answer).
 */
export async function phoneFacts(): Promise<{ model?: string; osVersion?: string }> {
  const told = await androidFacts()
  const ua = typeof navigator !== 'undefined' ? navigator.userAgent : ''
  const android = /Android (\d+)(?:[.\d]*)?(?:; ([^;)]+))?/.exec(ua)
  const ios = /(?:iPhone|iPad)[^)]*OS (\d+)/.exec(ua)
  const uaModel = android?.[2]?.replace(/\s*Build\/.*$/, '').trim()
  const model = told.model ?? (uaModel && uaModel !== 'K' ? uaModel : undefined)
  const version = told.version ?? (android ? Number(android[1]) : ios ? Number(ios[1]) : null)
  return {
    ...(model ? { model: model.slice(0, 64) } : {}),
    ...(version ? { osVersion: `${ios ? 'iOS' : 'Android'} ${version}` } : {}),
  }
}

/** Mark the document once, before the first paint, so nothing is ever drawn the expensive way first. */
export function applyLiteMode(): void {
  try {
    const root = document.documentElement
    if (isLowEndDevice()) {
      root.classList.add('lite')
      return
    }
    if (forced()) return
    // A phone that hides its age is asked for it; the answer comes a moment after the first paint.
    void androidFacts().then(({ version }) => {
      if (version !== null && version <= OLD_ANDROID) root.classList.add('lite')
    })
  } catch {
    /* cosmetic — never worth failing a start-up over */
  }
}
