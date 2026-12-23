import { useState } from 'react'
import { timingEarlier, timingReport } from '../lib/scanTiming'

/**
 * The ⏱ button of «ölçmə rejimi» (lib/scanTiming) — only ever rendered on a phone where the mode was
 * switched on. It sits above everything, the checklist included: the scan it is most needed for is
 * the one that is stuck on «Kamera hazırlanır».
 */
export function ScanTimingPanel() {
  const [open, setOpen] = useState(false)
  const [text, setText] = useState('')
  const [copied, setCopied] = useState(false)

  function show() {
    // Read when asked for, so it is the scan that has just happened and not the one at page load.
    setText([timingReport(), ...timingEarlier().map((r) => `— əvvəlki —\n${r}`)].join('\n\n'))
    setCopied(false)
    setOpen(true)
  }

  async function copy() {
    try {
      await navigator.clipboard.writeText(text)
      setCopied(true)
    } catch {
      // No clipboard on this page: the text is on screen, and can be selected by hand.
      setCopied(false)
    }
  }

  return (
    <>
      <button
        type="button"
        onClick={() => (open ? setOpen(false) : show())}
        aria-label="Ölçmə"
        className="fixed bottom-[calc(1rem+var(--safe-bottom))] left-4 z-[60] grid h-11 w-11 place-items-center rounded-full border border-white/20 bg-slate-800 text-lg text-white shadow-lg"
      >
        ⏱
      </button>
      {open && (
        <div className="fixed inset-x-3 bottom-[calc(5rem+var(--safe-bottom))] z-[60] max-h-[70vh] overflow-auto rounded-2xl border border-white/15 bg-slate-900 p-4 text-left shadow-2xl">
          <pre className="whitespace-pre-wrap break-words text-[11px] leading-relaxed text-slate-200 select-text">{text}</pre>
          <div className="mt-3 flex gap-2">
            <button type="button" onClick={() => void copy()} className="flex-1 rounded-xl bg-blue-600 py-2.5 text-sm font-bold text-white">
              {copied ? 'Kopyalandı ✓' : 'Kopyala'}
            </button>
            <button type="button" onClick={() => setOpen(false)} className="rounded-xl border border-white/15 px-4 py-2.5 text-sm font-semibold text-slate-200">
              Bağla
            </button>
          </div>
        </div>
      )}
    </>
  )
}
