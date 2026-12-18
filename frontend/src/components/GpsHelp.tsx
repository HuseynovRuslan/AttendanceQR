import { platform, type GeoFailKind } from '../lib/geo'
import { isIosApp, isNativeApp } from '../lib/host'

// "Turn on GPS" is three separate switches, and employees hunt for the wrong one: the phone's global
// location toggle, the browser app's own OS permission (the one everybody misses), and the per-site
// permission inside the browser. We show all three, in order, and highlight the likely culprit.

type Step = { title: string; body: string }

const STEPS: Record<ReturnType<typeof platform>, Step[]> = {
  android: [
    { title: 'Telefonun məkanı', body: 'Ekranı yuxarıdan aşağı sürüşdürün → «Məkan» (Location) ikonunu yandırın.' },
    { title: 'Brauzerin icazəsi', body: 'Ayarlar → Tətbiqlər → Chrome → İcazələr → Məkan → «Tətbiq istifadə edilərkən».' },
    { title: 'Saytın icazəsi', body: 'Chrome-da ünvan sətrinin solundakı 🔒 işarəsi → İcazələr → Məkan → «İcazə ver».' },
  ],
  ios: [
    { title: 'Telefonun məkanı', body: 'Ayarlar → Məxfilik və Təhlükəsizlik → «Məkan Xidmətləri» → yandırın.' },
    { title: 'Brauzerin icazəsi', body: 'Həmin siyahıda aşağı sürüşdürün → «Safari Saytları» → «Soruşarkən» seçin.' },
    { title: 'Saytın icazəsi', body: 'Safari-də ünvan sətrindəki «ᴀA» → Vebsayt Ayarları → Məkan → «İcazə ver».' },
  ],
  other: [
    { title: 'Cihazın məkanı', body: 'Əməliyyat sisteminin ayarlarından məkan xidmətini yandırın.' },
    { title: 'Saytın icazəsi', body: 'Ünvan sətrindəki 🔒 işarəsi → Məkan → «İcazə ver».' },
  ],
}

// Inside the QRLog Android app there is no Chrome to look for and no address bar: the permission belongs
// to the app itself. Sent to «Tətbiqlər → Chrome», people changed a setting this app never reads.
const APP_STEPS: Step[] = [
  STEPS.android[0],
  { title: 'Tətbiqin icazəsi', body: 'Ayarlar → Tətbiqlər → QRLog → İcazələr → Məkan → «Tətbiq istifadə edilərkən», «Dəqiq məkandan istifadə» açıq.' },
]

// The iPhone app: the same idea as above — the permission belongs to the app, there is no Safari and no
// address bar to look at — in the place iOS keeps it.
const IOS_APP_STEPS: Step[] = [
  STEPS.ios[0],
  { title: 'Tətbiqin icazəsi', body: 'Ayarlar → QRLog → Məkan → «Tətbiqdən istifadə edərkən» seçin, «Dəqiq Məkan» açıq olsun.' },
]

// The trap behind most repeat refusals. Android and Chrome both ask with a «this time» choice, and that
// permission is gone once the app closes — so the scan works today and is refused tomorrow. In the week
// to 04.10.2026, 56 people at Bakı Abadlıq were refused for location on three days or more. Exact
// button labels vary with the phone's language and version, so the wording leans on «bu dəfə».
const ONE_TIME_TRAP = {
  title: '«Bu dəfə» seçməyin',
  body: 'Telefon icazə soruşanda adında «bu dəfə» olan düyməni yox, «Hər ziyarətdə» və ya «Tətbiq istifadə edilərkən» düyməsini basın. «Bu dəfə» icazəsi tətbiq bağlananda silinir — sabah skan yenə alınmaz.',
}

/** Which step to point at. Chrome tells us the permission outright; on iOS we can't be sure, so we
 *  flag the two permission layers rather than pretend to know which one it is. */
function highlightFor(kind: GeoFailKind, os: ReturnType<typeof platform>): number[] {
  if (kind === 'denied') return os === 'other' ? [1] : [1, 2]
  // No answer at all is also what a phone with its location switched off gives, in the Android app.
  if (kind === 'unavailable' || kind === 'timeout') return [0]
  return []
}

const HEADLINE: Record<GeoFailKind, { title: string; detail: string }> = {
  denied: {
    title: 'Məkan icazəsi verilməyib',
    detail: 'Brauzer bu sayta məkanı vermir. Aşağıdakı vurğulanmış addımları yoxlayın.',
  },
  unavailable: {
    title: 'Telefonun məkanı bağlıdır',
    detail: 'Cihazın məkan xidməti sönülüdür — əvvəlcə onu yandırın.',
  },
  timeout: {
    title: 'GPS siqnal tapmadı',
    detail: 'Telefonun «Məkan»ı açıqdırsa, pəncərəyə yaxın və ya açıq yerə çıxın, 10 saniyə gözləyin və yenidən yoxlayın.',
  },
  unsupported: {
    title: 'Bu brauzer məkanı dəstəkləmir',
    detail: 'Səhifəni Chrome və ya Safari ilə açın.',
  },
}

export function GpsHelp({ kind, onRetry, busy }: { kind: GeoFailKind; onRetry: () => void; busy?: boolean }) {
  const os = platform()
  const ios = isIosApp()
  const all = ios ? IOS_APP_STEPS : isNativeApp() ? APP_STEPS : STEPS[os]
  // Without a signal there is one switch worth checking; the permissions have already been given.
  const steps = kind === 'timeout' ? all.slice(0, 1) : all
  const highlight = highlightFor(kind, os)
  const { title, detail: baseDetail } = HEADLINE[kind]
  // «Brauzer bu sayta…» is wrong inside the iPhone app: there it is the app that was refused.
  const detail = ios && kind === 'denied' ? 'Telefon QRLog tətbiqinə məkanı vermir. Aşağıdakı vurğulanmış addımı yoxlayın.' : baseDetail

  return (
    <div className="w-full max-w-sm rounded-2xl bg-slate-800 p-5 shadow-lg">
      <div className="text-center">
        <div className="text-5xl">📍</div>
        <h2 className="mt-2 text-lg font-bold text-white">{title}</h2>
        <p className="mt-1 text-sm text-slate-300">{detail}</p>
      </div>

      {kind === 'denied' && os === 'android' && (
        <div className="mt-4 rounded-xl border border-rose-400/60 bg-rose-500/10 p-3">
          <p className="text-sm font-semibold text-rose-200">⚠️ {ONE_TIME_TRAP.title}</p>
          <p className="mt-1 text-sm leading-relaxed text-rose-100/80">{ONE_TIME_TRAP.body}</p>
        </div>
      )}

      {kind !== 'unsupported' && (
        <ol className="mt-5 space-y-2">
          {steps.map((step, i) => {
            const on = highlight.includes(i)
            return (
              <li
                key={step.title}
                className={`rounded-xl border p-3 ${
                  on ? 'border-amber-400/60 bg-amber-400/10' : 'border-slate-700 bg-slate-900/40'
                }`}
              >
                <div className="flex items-center gap-2">
                  <span
                    className={`flex h-6 w-6 shrink-0 items-center justify-center rounded-full text-xs font-bold ${
                      on ? 'bg-amber-400 text-slate-900' : 'bg-slate-700 text-slate-300'
                    }`}
                  >
                    {i + 1}
                  </span>
                  <span className={`text-sm font-semibold ${on ? 'text-amber-200' : 'text-slate-200'}`}>
                    {step.title}
                  </span>
                </div>
                <p className="mt-1.5 pl-8 text-sm leading-relaxed text-slate-400">{step.body}</p>
              </li>
            )
          })}
        </ol>
      )}

      <button
        onClick={onRetry}
        disabled={busy}
        className="mt-5 w-full rounded-lg bg-white py-3 font-semibold text-slate-900 transition hover:bg-slate-200 disabled:opacity-60"
      >
        {busy ? 'Yoxlanılır…' : 'Yenidən yoxla'}
      </button>

      <p className="mt-3 text-center text-xs text-slate-500">
        Düzəlmirsə, administratora bildirin — problem panelə də düşdü.
      </p>
    </div>
  )
}
