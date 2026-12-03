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
 *  - Android 8 and older;
 *  - `deviceMemory` of 2 GB or less (a 3 GB phone reports 2);
 *  - four processor cores or fewer.
 * `localStorage['attendanceqr.lite']` = '1' or '0' overrides it either way, for support and testing.
 */

const KEY = 'attendanceqr.lite'

export function isLowEndDevice(): boolean {
  try {
    const forced = localStorage.getItem(KEY)
    if (forced === '1') return true
    if (forced === '0') return false
  } catch {
    /* no storage — decide by the hardware */
  }
  try {
    const android = /Android (\d+)/.exec(navigator.userAgent)
    if (!android) return false
    if (Number(android[1]) <= 8) return true
    const memory = (navigator as unknown as { deviceMemory?: number }).deviceMemory
    if (typeof memory === 'number' && memory <= 2) return true
    const cores = navigator.hardwareConcurrency
    return typeof cores === 'number' && cores > 0 && cores <= 4
  } catch {
    return false
  }
}

/** Mark the document once, before the first paint, so nothing is ever drawn the expensive way first. */
export function applyLiteMode(): void {
  try {
    if (isLowEndDevice()) document.documentElement.classList.add('lite')
  } catch {
    /* cosmetic — never worth failing a start-up over */
  }
}
