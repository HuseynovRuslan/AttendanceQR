import { describe, expect, it } from 'vitest'
import { dayFaceFlagged, exitCheckView, exitPhotoMissingText } from './exitSelfie'

/**
 * «Çıxış selfisi» on a manager's screen: a missing selfie is never a match, a check that could not be made says so,
 * and only a flagged verdict with its photo in storage — while the company has the module on — offers the photo.
 */
describe('how the exit face check reads', () => {
  it('says nothing where the check did not apply', () => {
    expect(exitCheckView(null, null, null, false, true)).toBeNull()
    expect(exitCheckView(undefined, undefined, undefined, false, false)).toBeNull()
  })

  it('a match is a tick and its score, and never opens the photograph', () => {
    expect(exitCheckView('Ok', 97, null, true, true)).toMatchObject({ tone: 'ok', text: '✓ 97%', canOpen: false })
  })

  it.each([
    ['Mismatch', 31, 'Uyğunsuz 31%'],
    ['MultiFace', 88, 'Çoxlu üz'],
    ['NoFace', null, 'Üz yoxdur'],
  ])('%s is flagged, in words, and opens the photograph while the module is on', (status, score, text) => {
    expect(exitCheckView(status, score, null, true, true)).toMatchObject({ tone: 'flag', text, canOpen: true })
    expect(exitCheckView(status, score, null, true, false)?.canOpen).toBe(false)
    expect(exitCheckView(status, score, null, false, true)?.canOpen).toBe(false)
  })

  it('a missing selfie is never a tick: «Şəkil yoxdur», with the reason in words', () => {
    const v = exitCheckView('NotChecked', null, 'denied', false, true)!
    expect(v).toMatchObject({ tone: 'missing', text: 'Şəkil yoxdur', canOpen: false })
    expect(v.title).toBe('Çıxış şəkli yoxdur: kameraya icazə verilmədi')
    expect(v.text).not.toContain('✓')
  })

  it('waiting for the check reads as waiting; with the module off since, as not checked', () => {
    expect(exitCheckView('NotChecked', null, null, true, true)).toMatchObject({ tone: 'pending', text: 'Yoxlanılır' })
    expect(exitCheckView('NotChecked', null, null, true, false)).toMatchObject({ tone: 'muted', text: 'Yoxlanmayıb' })
  })

  it('no reference and a check that could not be made are said, and are not matches', () => {
    expect(exitCheckView('NoReference', null, null, true, true)).toMatchObject({ tone: 'muted', text: 'Referans yox', canOpen: false })
    expect(exitCheckView('Error', null, null, true, true)).toMatchObject({ tone: 'muted', text: 'Yoxlanmadı', canOpen: false })
  })

  it('every reason the server keeps has words, and an unknown one does not leak its code', () => {
    for (const code of ['left', 'unsupported', 'busy', 'denied', 'notfound', 'noframe', 'timeout', 'error',
      'notsent', 'invalid', 'notstored', 'uploadfailed'])
      expect(exitPhotoMissingText(code)).not.toBe('səbəb məlum deyil')
    expect(exitPhotoMissingText('<script>')).toBe('səbəb məlum deyil')
    expect(exitPhotoMissingText(null)).toBe('səbəb məlum deyil')
  })
})

describe('«Üzü uyğun gəlməyənlər» on the board counts the exit too', () => {
  it('a flagged departure is a row to look at, as a flagged arrival is', () => {
    expect(dayFaceFlagged({ faceMatchStatus: 'Ok', checkOutFaceMatchStatus: 'Mismatch' })).toBe(true)
    expect(dayFaceFlagged({ faceMatchStatus: 'Ok', checkOutFaceMatchStatus: 'MultiFace' })).toBe(true)
    expect(dayFaceFlagged({ faceMatchStatus: 'Ok', checkOutFaceMatchStatus: 'NoFace' })).toBe(true)
    expect(dayFaceFlagged({ faceMatchStatus: 'Mismatch', checkOutFaceMatchStatus: 'Ok' })).toBe(true)
  })

  it('no photo, no reference, an error or a wait is not a flag — and a company without the module counts as before', () => {
    for (const exit of ['Ok', 'NotChecked', 'NoReference', 'Error', null, undefined]) {
      expect(dayFaceFlagged({ faceMatchStatus: 'Ok', checkOutFaceMatchStatus: exit })).toBe(false)
    }
    expect(dayFaceFlagged({ faceMatchStatus: 'NoFace' })).toBe(true)
    expect(dayFaceFlagged({ faceMatchStatus: null })).toBe(false)
  })
})
