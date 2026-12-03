// The pre-scan verification, made visible. The three checks (device binding, location, camera) really
// do run before a scan; this just animates them one after another so it reads as a deliberate,
// thorough process rather than a hidden pause. Honest: each row reflects a real result.

export type CheckStep = 'idle' | 'run' | 'ok' | 'warn' | 'fail'

export interface ScanChecks {
  device: CheckStep
  location: CheckStep
  camera: CheckStep
}

const ICONS: Record<string, string> = {
  device: '<rect x="7" y="2" width="10" height="20" rx="2"/><circle cx="12" cy="18" r="1" fill="currentColor" stroke="none"/>',
  location: '<path d="M20 10c0 6-8 12-8 12s-8-6-8-12a8 8 0 0 1 16 0z"/><circle cx="12" cy="10" r="3"/>',
  camera: '<path d="M23 19a2 2 0 0 1-2 2H3a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h4l2-3h6l2 3h4a2 2 0 0 1 2 2z"/><circle cx="12" cy="13" r="4"/>',
}

const ROWS: { key: keyof ScanChecks; label: string; hint: string }[] = [
  { key: 'device', label: 'Cihaz təsdiqlənir', hint: 'Bu telefon hesabınıza bağlıdır' },
  { key: 'location', label: 'Məkan yoxlanılır', hint: 'İş yerində olduğunuz təsdiqlənir' },
  { key: 'camera', label: 'Kamera hazırlanır', hint: 'QR skanı üçün kamera açılır' },
]

function Indicator({ step }: { step: CheckStep }) {
  if (step === 'ok' || step === 'warn') {
    const color = 'bg-blue-500 shadow-[0_0_15px_rgba(37,99,235,0.5)]'
    return (
      <span className={`check-pop grid h-8 w-8 place-items-center rounded-full ${color} text-white`}>
        <svg viewBox="0 0 24 24" className="h-5 w-5" fill="none" stroke="currentColor" strokeWidth="3" strokeLinecap="round" strokeLinejoin="round"><path d="M20 6 9 17l-5-5" /></svg>
      </span>
    )
  }
  if (step === 'fail') {
    return (
      <span className="check-pop grid h-8 w-8 place-items-center rounded-full bg-rose-500 shadow-[0_0_15px_rgba(244,63,94,0.5)] text-white">
        <svg viewBox="0 0 24 24" className="h-5 w-5" fill="none" stroke="currentColor" strokeWidth="3" strokeLinecap="round"><path d="M6 6l12 12M18 6L6 18" /></svg>
      </span>
    )
  }
  if (step === 'run') {
    return <span className="spinner h-8 w-8 rounded-full border-[3px] border-blue-500/20 border-t-blue-400" />
  }
  return <span className="h-8 w-8 rounded-full border-[2px] border-white/10" />
}

/**
 * `onRetry` — given once the position is taking longer than is ordinary. The checklist then says what
 * the person can do about it, and offers to ask again. It stays up meanwhile: what is behind it has
 * nothing to show until there is a position.
 */
export function ScanChecklist({ checks, waitingHint, onRetry }: {
  checks: ScanChecks
  waitingHint?: string | null
  onRetry?: () => void
}) {
  return (
    // Solid, with no blur behind the panel or its rows. It used to be 95 % opaque over a blur of the
    // page beneath — the page with the camera picture about to open on it — so the phone blurred a
    // full screen, three rows deep, for an effect nobody could see through the other 95 %.
    <div className="absolute inset-0 z-40 flex overflow-y-auto bg-[#080C14] px-6">
     {/* Centred while it fits, scrolled when it does not — a small phone with the help below. */}
     <div className="m-auto flex w-full flex-col items-center gap-6 py-4">
      {/* QRLog Ambient background light */}
      <div className="lite-hide pointer-events-none absolute h-64 w-64 rounded-full bg-blue-600/15 blur-3xl" />

      <p className="text-xl font-extrabold tracking-tight text-white">Yoxlanılır…</p>

      <div className="relative w-full max-w-sm space-y-3">
        {ROWS.map((row) => {
          const step = checks[row.key]
          const active = step !== 'idle'
          return (
            <div
              key={row.key}
              className={`flex items-center gap-4 rounded-3xl border p-4 transition-all duration-500 ${
                active
                  ? 'border-white/15 bg-slate-900/80 shadow-lg'
                  : 'border-white/[0.05] bg-white/[0.02] opacity-40'
              }`}
            >
              <span
                className={`grid h-11 w-11 shrink-0 place-items-center rounded-2xl transition-all ${
                  step === 'ok' ? 'border border-blue-500/30 bg-blue-500/15 text-blue-400'
                  : step === 'warn' ? 'border border-blue-500/30 bg-blue-500/15 text-blue-400'
                  : step === 'fail' ? 'border border-rose-500/30 bg-rose-500/15 text-rose-400'
                  : 'border border-white/10 bg-white/5 text-slate-400'
                }`}
              >
                <svg viewBox="0 0 24 24" className="h-5 w-5" fill="none" stroke="currentColor" strokeWidth={2} strokeLinecap="round" strokeLinejoin="round" dangerouslySetInnerHTML={{ __html: ICONS[row.key] }} />
              </span>
              <div className="min-w-0 flex-1">
                <div className="text-sm font-bold text-white">{row.label}</div>
                {waitingHint && row.key === 'location' && checks.location === 'run' && (
                  <div className="text-xs font-semibold text-amber-300">{waitingHint}</div>
                )}
                <div className="text-xs font-medium text-slate-400">{row.hint}</div>
              </div>
              <Indicator step={step} />
            </div>
          )
        })}
      </div>

      {onRetry && (
        <div className="relative w-full max-w-sm rounded-3xl border border-amber-500/30 bg-amber-500/10 p-4 text-left" role="status">
          <p className="text-sm font-bold text-amber-200">Telefon yerinizi hələ tapmayıb</p>
          <ul className="mt-2 list-disc space-y-1 pl-5 text-xs font-medium leading-relaxed text-amber-100/90">
            <li>Telefonda «Məkan» (GPS) açıq olsun.</li>
            <li>Pəncərəyə yaxın və ya açıq yerə çıxın.</li>
          </ul>
          <button
            type="button"
            onClick={onRetry}
            className="mt-3 w-full rounded-xl bg-amber-400 py-3 text-sm font-bold text-slate-950 transition active:scale-[0.98] cursor-pointer"
          >
            Yenidən yoxla
          </button>
        </div>
      )}
     </div>

      <style>{`
        @keyframes spin { to { transform: rotate(360deg); } }
        .spinner { animation: spin 0.7s linear infinite; }
        @keyframes pop { 0% { transform: scale(0.4); opacity: 0; } 60% { transform: scale(1.15); } 100% { transform: scale(1); opacity: 1; } }
        .check-pop { animation: pop 0.35s cubic-bezier(0.34, 1.56, 0.64, 1); }
      `}</style>
    </div>
  )
}
