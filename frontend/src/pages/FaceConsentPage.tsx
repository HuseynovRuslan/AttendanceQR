import { useCallback, useEffect, useRef, useState } from 'react'
import { answerFaceConsent, getMyProfile } from '../api/attendance'
import { useAuth } from '../auth/AuthContext'
import { FaceConsentCard } from '../components/FaceConsentCard'
import { SubPageHeader } from '../components/SubPageHeader'
import type { FaceConsentAnswer } from '../lib/faceConsent'

const STATE: Record<FaceConsentAnswer, string> = {
  agreed: 'Razısınız — selfiləriniz müqayisə olunur.',
  refused: 'Razı deyilsiniz — selfiləriniz müqayisə olunmur, onlara rəhbəriniz baxır.',
  none: 'Hələ cavab verməmisiniz.',
}

/** «Üz müqayisəsi» in the profile: the answer as the server has it, and the same text and buttons to change it. Unlike
 *  before a scan, nobody is waiting here, so a change that was not saved is said. */
export function FaceConsentPage() {
  const { employeeId } = useAuth()
  const owner = useRef(employeeId).current
  const [answer, setAnswer] = useState<FaceConsentAnswer | null>(null)
  const [loadFailed, setLoadFailed] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [saved, setSaved] = useState(false)

  const load = useCallback(async () => {
    setLoadFailed(false)
    const r = await getMyProfile(undefined, { asOwner: owner }).catch(() => null)
    if (r?.status === 200 && r.data?.faceConsent) setAnswer(r.data.faceConsent)
    else setLoadFailed(true)
  }, [owner])

  useEffect(() => { void load() }, [load])

  async function change(agree: boolean) {
    setBusy(true)
    setError(null)
    setSaved(false)
    const r = await answerFaceConsent(agree, { asOwner: owner }).catch(() => null)
    setBusy(false)
    if (r?.status === 200) {
      setAnswer(agree ? 'agreed' : 'refused')
      setSaved(true)
    } else {
      setError('Yadda saxlanılmadı — əvvəlki cavabınız qalır. İnterneti yoxlayıb yenidən cəhd edin.')
    }
  }

  return (
    <div className="min-h-screen bg-slate-50">
      <SubPageHeader title="Üz müqayisəsi" />
      <main className="mx-auto max-w-md space-y-3 px-4 pt-4 pb-[calc(2rem+var(--safe-bottom))]">
        {answer && (
          <p role="status" className="rounded-2xl border border-slate-200 bg-white p-4 text-sm font-semibold text-slate-900">
            {saved && 'Yadda saxlanıldı. '}{STATE[answer]}
          </p>
        )}
        {loadFailed && (
          <div role="alert" className="rounded-2xl bg-red-50 p-4 text-sm text-red-700">
            Cavabınız oxunmadı. İnterneti yoxlayın.{' '}
            <button type="button" onClick={() => void load()} className="font-semibold underline">Yenidən yoxla</button>
          </div>
        )}
        {answer && <FaceConsentCard busy={busy} error={error} onAnswer={(agree) => void change(agree)} />}
      </main>
    </div>
  )
}
