import { useEffect, useState } from 'react'
import { enablePush, isSubscribed, markPushGateShown, pushPermission, pushServerEnabled, pushSupported } from '../lib/push'
import { isStandalone } from '../lib/device'
import { isIosApp } from '../lib/host'

/**
 * The "turn notifications on" step shown before a check-in. Scanning is the only time employees open
 * the app at all, so it is the only place this can realistically be asked — but it is rationed, or it
 * becomes a wall: at most once a day, only before a check-IN (never on the way out), and only for the
 * first few days (see shouldShowPushGate). After that the soft in-card prompt carries on alone.
 *
 * It offers no "later" on the ask itself — but it is not a hard block, and cannot be: on iPhone in a
 * Safari tab the push APIs do not exist, and a browser that was once refused will never prompt again.
 * Gating the scan on something those people physically cannot do would stop them recording attendance,
 * which matters far more than a notification.
 */
export function PushGate({ onDone }: { onDone: () => void }) {
  const [state, setState] = useState<'checking' | 'ask' | 'install' | 'blocked'>('checking')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)

  useEffect(() => {
    let cancelled = false
    void (async () => {
      // The iPhone app has no push yet (T-106): nothing to ask, and the «install» card below is browser
      // advice that makes no sense inside an installed app. Step aside at once — never in front of a scan.
      if (isIosApp()) {
        if (!cancelled) onDone()
        return
      }
      // Already on — nothing to ask, and it must not cost them a tap.
      if (pushSupported() && pushPermission() !== 'denied' && (await isSubscribed())) {
        if (!cancelled) onDone()
        return
      }
      // A server that sends no push has nothing to ask for — not even once a day.
      if (pushSupported() && !(await pushServerEnabled())) {
        if (!cancelled) onDone()
        return
      }
      if (cancelled) return
      // From here the gate is genuinely shown, so it counts against today's one allowance.
      markPushGateShown()
      if (!pushSupported()) {
        // No push in this context at all. On iOS that means "not installed to the home screen yet".
        setState(isStandalone() ? 'blocked' : 'install')
      } else if (pushPermission() === 'denied') {
        setState('blocked')
      } else {
        setState('ask')
      }
    })()
    return () => {
      cancelled = true
    }
  }, [onDone])

  async function turnOn() {
    setBusy(true)
    setError(null)
    const r = await enablePush()
    setBusy(false)
    if (r === 'ok') onDone()
    else if (r === 'denied') setState('blocked')
    else if (r === 'disabled' || r === 'unsupported') onDone()
    else setError('Alınmadı. Yenidən cəhd edin.')
  }

  if (state === 'checking') return <div className="min-h-[40vh]" aria-busy="true" />

  return (
    <div className="w-full max-w-sm rounded-2xl bg-slate-800 p-6 text-center text-white shadow-lg">
      <div className="text-5xl">🔔</div>

      {state === 'ask' && (
        <>
          <h2 className="mt-3 text-xl font-bold text-white">Bildirişləri aktiv edin</h2>
          <p className="mt-2 text-sm text-slate-300">
            Şirkət elanları, növbənin başlaması və bitməsi barədə xatırlatmalar telefonunuza bu yolla
            çatdırılır. Çıxış qeyd edilmədikdə həmin gün <b className="text-white">0 saat</b> hesablanır.
          </p>
          <button
            onClick={() => void turnOn()}
            disabled={busy}
            className="mt-5 w-full rounded-xl bg-white py-3.5 text-base font-extrabold text-slate-900 disabled:opacity-60"
          >
            {busy ? 'Aktivləşdirilir…' : 'Aktiv et və davam et'}
          </button>
          {error && <div className="mt-3 text-sm text-red-300">{error}</div>}
        </>
      )}

      {state === 'install' && (
        <>
          <h2 className="mt-3 text-xl font-bold text-white">Proqramı ana ekrana əlavə edin</h2>
          <p className="mt-2 text-sm text-slate-300">
            Brauzer səhifəsində bildiriş dəstəklənmir. Aşağıdakı <b>Paylaş</b> düyməsi →
            <b> «Ana ekrana əlavə et»</b> seçin və proqramı oradan açın — bildirişlər işləyəcək.
          </p>
          <button onClick={onDone} className="mt-5 w-full rounded-xl bg-slate-700 py-3 font-semibold">
            Davam et
          </button>
        </>
      )}

      {state === 'blocked' && (
        <>
          <h2 className="mt-3 text-xl font-bold text-white">Bildirişlər bağlıdır</h2>
          <p className="mt-2 text-sm text-slate-300">
            Bildirişlərə icazə bloklanıb. Elanları və xatırlatmaları almaq üçün brauzer
            parametrlərindən bu sayta bildiriş icazəsi verin.
          </p>
          <button onClick={onDone} className="mt-5 w-full rounded-xl bg-slate-700 py-3 font-semibold">
            Davam et
          </button>
        </>
      )}
    </div>
  )
}
