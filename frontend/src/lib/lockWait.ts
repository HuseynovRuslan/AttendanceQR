/**
 * How long a sign-in lock lasts, the way a person would say it: minutes up to two hours, hours beyond.
 *
 * Since the audit's SEC-006 an account can be shut for most of a day (thirty wrong PINs in 24 hours), and
 * «1380 dəqiqə sonra» tells nobody anything. The server still answers in minutes.
 */
export function lockWait(minutes: number): string {
  if (minutes >= 120) return `${Math.ceil(minutes / 60)} saat`
  return `${minutes} dəqiqə`
}
