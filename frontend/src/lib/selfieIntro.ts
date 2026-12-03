/**
 * Who still needs «İndi şəkil çəkiləcək» — the card shown between the poster and the front camera.
 *
 * It explains how to hold the phone, and it is for people who have not done it yet. Shown every
 * morning it was one more tap, or six seconds, for somebody on their two-hundredth check-in
 * (owner's decision, 03.12.2026). So: the first three on this phone, and again whenever the last
 * photo showed no face, which is when the explanation is needed most.
 *
 * Skipping the card never makes the photo a surprise: the preview, «Ekrana baxın» and the countdown
 * are on screen before anything is taken, every time.
 *
 * Counted per person, because a brigade shares one phone. When the phone cannot remember (private
 * mode, a full quota) the card is simply shown, as it always was.
 */

const KEY = 'attendanceqr.selfieIntro.'
export const INTRO_TIMES = 3

function timesSeen(employeeId: string): number {
  const n = Number(localStorage.getItem(KEY + employeeId) ?? 0)
  return Number.isFinite(n) && n > 0 ? n : 0
}

export function needsSelfieIntro(employeeId: string | null | undefined, lastPhotoHadNoFace: boolean): boolean {
  if (lastPhotoHadNoFace || !employeeId) return true
  try {
    return timesSeen(employeeId) < INTRO_TIMES
  } catch {
    return true
  }
}

export function countSelfieIntro(employeeId: string | null | undefined): void {
  if (!employeeId) return
  try {
    localStorage.setItem(KEY + employeeId, String(timesSeen(employeeId) + 1))
  } catch {
    /* cannot remember — it will be shown again */
  }
}
