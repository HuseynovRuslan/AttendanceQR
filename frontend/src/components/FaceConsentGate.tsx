import { useRef, useState, type ReactNode } from 'react'
import { answerFaceConsent } from '../api/attendance'
import { useAuth } from '../auth/AuthContext'
import { shouldAskFaceConsent } from '../lib/faceConsent'
import { FaceConsentCard } from './FaceConsentCard'

/** Somebody is standing at the poster: past this the scan goes on, and the question comes again next time. */
const SAVE_PATIENCE_MS = 6000

/**
 * iPhone app: the question on face comparison, put once before the first screen that takes a selfie. The screen itself
 * is not there until it is answered, so no camera is open behind the question.
 *
 * It never costs anybody a check-in. Whether to ask is decided at once from what the phone already knows, never waited
 * for, and never again while the screen is up. Either button leads on to the scan, and so does an answer that could not
 * be sent: the server then has none, compares nothing from this app, and the next scan asks again.
 */
export function FaceConsentGate({ children }: { children: ReactNode }) {
  const { employeeId } = useAuth()
  const owner = useRef(employeeId).current
  const [ask, setAsk] = useState(() => shouldAskFaceConsent(owner))
  const [busy, setBusy] = useState(false)

  if (!ask) return <>{children}</>

  async function answer(agree: boolean) {
    if (busy) return
    setBusy(true)
    await Promise.race([
      answerFaceConsent(agree, { asOwner: owner }).catch(() => null),
      new Promise((resolve) => setTimeout(resolve, SAVE_PATIENCE_MS)),
    ])
    setAsk(false)
  }

  return (
    <div className="min-h-screen bg-slate-50 px-4 pt-[calc(1rem+var(--safe-top))] pb-[calc(1.5rem+var(--safe-bottom))]">
      <main className="mx-auto max-w-md">
        <h1 className="mb-3 text-xl font-bold text-slate-900">Üz müqayisəsi</h1>
        <FaceConsentCard busy={busy} onAnswer={(agree) => void answer(agree)} />
      </main>
    </div>
  )
}
