import { describe, expect, it } from 'vitest'
import { dayFaceFlagged, exitCheckView, exitPhotoMissingText } from './exitSelfie'

/**
 * «Çıxış selfisi» on a manager's screen: a missing selfie is never a match, a check that could not be made says so,
 * and every selfie in storage — a match too, and one still waiting for its check (owner, 08.12.2026) — offers the photo
 * while the company has the module on. A selfie still in the upload queue, or none at all, offers nothing.
 */
describe('how the exit face check reads', () => {
  it('says nothing where the check did not apply', () => {
    expect(exitCheckView(null, null, null, false, true)).toBeNull()
    expect(exitCheckView(undefined, undefined, undefined, false, false)).toBeNull()
  })

  it('a match is a tick and its score, and its photograph opens like any other', () => {
    expect(exitCheckView('Ok', 97, null, true, true)).toMatchObject({ tone: 'ok', text: '✓ 97%', canOpen: true })
    expect(exitCheckView('Ok', 97, null, true, false)?.canOpen).toBe(false)
    expect(exitCheckView('Ok', 97, null, false, true)?.canOpen).toBe(false)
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

  it('waiting for the check reads as waiting; its photo opens once it is in storage, not while it is queued', () => {
    // Stored and not yet judged — or never to be: no face service configured. The photograph is there.
    expect(exitCheckView('NotChecked', null, null, true, true)).toMatchObject({ tone: 'pending', text: 'Yoxlanılır', canOpen: true })
    // Still in the upload queue: nothing to open yet.
    expect(exitCheckView('NotChecked', null, null, false, true)).toMatchObject({ tone: 'pending', canOpen: false })
    // The module switched off since: not offered, as no exit photo is.
    expect(exitCheckView('NotChecked', null, null, true, false)).toMatchObject({ tone: 'muted', text: 'Yoxlanmayıb', canOpen: false })
  })

  it('no reference and a check that could not be made are said, are not matches, and their stored photo opens', () => {
    expect(exitCheckView('NoReference', null, null, true, true)).toMatchObject({ tone: 'muted', text: 'Referans yox', canOpen: true })
    expect(exitCheckView('Error', null, null, true, true)).toMatchObject({ tone: 'muted', text: 'Yoxlanmadı', canOpen: true })
    expect(exitCheckView('Error', null, null, true, false)?.canOpen).toBe(false)
  })

  it('an exit selfie not agreed to be compared: never a match, and it opens for the manager to look', () => {
    const view = exitCheckView('Skipped', null, null, true, true)
    expect(view).toMatchObject({ tone: 'muted', text: 'Müqayisəsiz', canOpen: true })
    expect(view?.title).toContain('razılıq verməyib — şəklə özünüz baxın')
    expect(exitCheckView('Skipped', null, null, false, true)?.canOpen).toBe(false)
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
