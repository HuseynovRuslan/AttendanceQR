import type { SiteVisit } from '../../api/siteVisits'

/** One word per state, for management. */
export const STATUS_TEXT: Record<SiteVisit['status'], string> = {
  Verified: 'Üz təsdiqləndi',
  Approved: 'Rəhbər təsdiqlədi',
  Pending: 'Üz yoxlanılır',
  NeedsReview: 'Baxılmalıdır',
  Rejected: 'Rədd edilib',
}

/** The badge carries the word; the colour only repeats it. */
export const STATUS_BADGE: Record<SiteVisit['status'], string> = {
  Verified: 'b-present',
  Approved: 'b-present',
  Pending: 'b-permission',
  NeedsReview: 'b-late',
  Rejected: 'b-absent',
}

/**
 * Why the face check did not confirm the visit by itself — what a manager deciding it needs to know. A decided visit
 * keeps this: a manager's «yes» never turns into «the face matched».
 */
export function faceReason(v: Pick<SiteVisit, 'faceStatus' | 'faceScore'>): string | null {
  switch (v.faceStatus) {
    case 'Mismatch': return `Üz etalon şəkillə uyğun gəlmədi${v.faceScore != null ? ` (${v.faceScore}%)` : ''}`
    case 'NoFace': return 'Şəkildə üz görünmür'
    case 'MultiFace': return 'Şəkildə bir neçə üz var'
    case 'NoReference': return 'İşçinin etalon şəkli yoxdur — üz müqayisə olunmayıb'
    case 'Skipped': return 'İşçi üz müqayisəsinə razılıq verməyib — şəklə özünüz baxın'
    case 'Unverifiable': return 'Üz yoxlanıla bilmədi (xidmət cavab vermədi və ya şəkil artıq silinib)'
    case 'Pending': return 'Üz hələ yoxlanılmayıb'
    default: return null
  }
}

/**
 * The other reason a visit waits for a manager, whatever its face says: it reached the server more than 24 hours after
 * the phone says it was made (SiteVisitRules.LateSyncAfter), so its time rests on the phone's clock alone.
 */
export const LATE_SYNC_TEXT = 'Serverə 24 saatdan gec çatıb — vaxt telefonun saatına görə yazılıb, yoxlayın'

/** What a refused decision means, in the panel's words. */
export function reviewErrorText(code: string | undefined): string {
  switch (code) {
    case 'AlreadyReviewed': return 'Bu ziyarət barədə artıq qərar verilib.'
    case 'NothingToReview': return 'Bu ziyarətin üzü artıq təsdiqlənib — qərar lazım deyil.'
    case 'OwnVisit': return 'Öz ziyarətiniz barədə qərar verə bilməzsiniz.'
    case 'NoteRequired': return 'Rədd etmə səbəbini yazın — işçi onu görəcək.'
    case 'NoteTooLong': return 'Qeyd çox uzundur — 500 simvoldan az yazın.'
    case 'VisitNotFound': return 'Ziyarət tapılmadı və ya sizin filiallarınıza aid deyil.'
    case 'OutOfScope': return 'Bu işçinin ziyarəti barədə qərar vermək səlahiyyətiniz yoxdur.'
    case 'NotDuringImpersonation': return 'Dəstək sessiyasında ziyarət barədə qərar vermək olmaz.'
    default: return 'Alınmadı. Yenidən cəhd edin.'
  }
}
