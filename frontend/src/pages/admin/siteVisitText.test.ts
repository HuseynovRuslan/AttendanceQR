import { describe, expect, it } from 'vitest'
import { reviewErrorText } from './siteVisitText'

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
