import { EXIT_TONE_STYLE, exitCheckView } from '../lib/exitSelfie'

/**
 * «Çıxış selfisi» — the exit face check's word on a day, beside the check-out time. Nothing where the check did not
 * apply (the company did not have it then, or the person is exempt). The words and the rule are lib/exitSelfie's.
 */
export function ExitCheckTag({ status, score, missing, hasPhoto = false, moduleOn }: {
  status?: string | null
  score?: number | null
  missing?: string | null
  hasPhoto?: boolean
  moduleOn: boolean
}) {
  const view = exitCheckView(status, score, missing, hasPhoto, moduleOn)
  if (!view) return null
  return (
    <span className="tag" title={view.title} style={{ marginLeft: 6, ...EXIT_TONE_STYLE[view.tone] }}>
      <span aria-hidden="true">📷</span>
      {view.text}
      <span style={{ position: 'absolute', width: 1, height: 1, overflow: 'hidden', clip: 'rect(0 0 0 0)', whiteSpace: 'nowrap' }}>
        {` — ${view.title}`}
      </span>
    </span>
  )
}
