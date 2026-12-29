import { IconChevronDown } from '../../components/icons'

/**
 * «Əvvəlki dəyişikliklər (3)» — the older entries of a change history, folded under the newest one (HR Faza 1A, UX pass
 * of 29.12.2026). The newest change is what a reader comes for; the rest is one tap away rather than a column of
 * entries pushing the next card down the page.
 */
export function HistoryToggle({ open, older, controls, onToggle }: {
  open: boolean
  /** How many entries are folded away — every one but the newest. */
  older: number
  /** The id of the list it opens. */
  controls: string
  onToggle: () => void
}) {
  return (
    <button
      type="button"
      className="btn btn-ghost btn-sm hrp-more"
      aria-expanded={open}
      aria-controls={controls}
      onClick={onToggle}
    >
      {open ? 'Əvvəlki dəyişiklikləri gizlət' : `Əvvəlki dəyişikliklər (${older})`}
      <IconChevronDown aria-hidden="true" />
    </button>
  )
}
