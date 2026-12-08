// The rules of «Referansı sıfırla», mirrored from the server (AdminController.ReferenceResetReasonRefusal,
// ReferencePhotoAudit): a reason is required and kept in the audit log; a reset of everyone is confirmed by typing the
// number of people it touches.

/** The longest reason the audit row keeps, in characters (ReferencePhotoAudit.MaxReasonLength). */
export const REFERENCE_REASON_MAX = 300

/** The reason as the server keeps it: trimmed, every run of whitespace (a newline too) one space. */
export function cleanReason(text: string): string {
  return text.trim().replace(/\s+/g, ' ')
}

/** What is wrong with the reason — or null when it can be sent. */
export function reasonProblem(text: string): string | null {
  const clean = cleanReason(text)
  if (clean.length === 0) return 'Səbəbi yazın'
  if (clean.length > REFERENCE_REASON_MAX) return `Səbəb ${REFERENCE_REASON_MAX} simvoldan uzun ola bilməz`
  return null
}

/** The second confirmation of a reset of everyone: the number typed back is exactly the number shown. */
export function countConfirmed(typed: string, count: number): boolean {
  return count > 0 && typed.trim() === String(count)
}

/** The server's refusal of a reset, for the admin. */
export function resetRefusalText(error: string | undefined): string {
  switch (error) {
    case 'ReasonRequired':
      return 'Səbəbi yazın'
    case 'ReasonTooLong':
      return `Səbəb çox uzundur: ${REFERENCE_REASON_MAX} simvola qədər yazın (dırnaq və < > kimi işarələr daha çox yer tutur)`
    case 'ReferenceChanged':
      return 'Bu arada referans dəyişib — heç nə sıfırlanmadı. Səhifəni yeniləyib yenidən baxın.'
    case 'ExpectedCountRequired':
      return 'İşçi sayı təsdiqlənməyib'
    case 'EmployeeNotFound':
      return 'İşçi tapılmadı'
    default:
      return 'Referans sıfırlanmadı'
  }
}
