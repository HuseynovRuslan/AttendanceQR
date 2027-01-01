/**
 * One colour for each state of a day, on every page of the panel: the dashboard, the attendance board, the statistics.
 * Blue is «at work now», green «done», red «did not come», amber «allowed», purple «away with a reason», teal «away on
 * business», grey «nothing to do about it». The badges say the same through the st-… classes (StatusBadge, look.css).
 */
export type DayTone = 'blue' | 'leaf' | 'clay' | 'amber' | 'purple' | 'teal' | 'slate'

export const DAY_TONE = {
  atWork: 'blue',
  done: 'leaf',
  absent: 'clay',
  permission: 'amber',
  vacation: 'purple',
  sick: 'purple',
  unpaid: 'purple',
  trip: 'teal',
  pending: 'slate',
  onboarding: 'slate',
  rest: 'slate',
  dayOff: 'slate',
  flexNoScan: 'slate',
} as const satisfies Record<string, DayTone>

const DOT: Record<DayTone, string> = {
  blue: 'var(--blue)',
  leaf: 'var(--ok-t)',
  clay: 'var(--clay)',
  amber: 'var(--amber)',
  purple: 'var(--purple)',
  teal: 'var(--teal)',
  slate: 'var(--c400)',
}

/** The same colour for a small dot beside the word. */
export function dayDot(state: keyof typeof DAY_TONE): string {
  return DOT[DAY_TONE[state]]
}
