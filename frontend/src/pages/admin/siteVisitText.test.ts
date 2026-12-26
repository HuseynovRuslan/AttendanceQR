import { describe, expect, it } from 'vitest'
import { faceReason, reviewErrorText } from './siteVisitText'

describe('a refused visit decision, in the panel’s words', () => {
  it('names each refusal the server gives instead of «Alınmadı»', () => {
    const generic = reviewErrorText(undefined)
    for (const code of ['AlreadyReviewed', 'NothingToReview', 'OwnVisit', 'NoteRequired', 'NoteTooLong', 'VisitNotFound',
      'OutOfScope', 'NotDuringImpersonation']) {
      expect(reviewErrorText(code)).not.toBe(generic)
    }
    expect(reviewErrorText('NotDuringImpersonation')).toContain('Dəstək sessiyasında')
    expect(reviewErrorText('OutOfScope')).toContain('səlahiyyətiniz yoxdur')
  })
})

describe('why a visit waits for a manager', () => {
  it('a visit whose person has not agreed to a comparison says so, and who has to look', () => {
    expect(faceReason({ faceStatus: 'Skipped', faceScore: null })).toBe('İşçi üz müqayisəsinə razılıq verməyib — şəklə özünüz baxın')
  })
})
