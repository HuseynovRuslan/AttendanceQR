import type { ReactNode } from 'react'

/** One setting: what it is on the left, the control on the right; on a phone one under the other. */
export function SettingRow({ title, hint, children }: { title: ReactNode; hint?: ReactNode; children?: ReactNode }) {
  return (
    <div className="set-row">
      <div className="set-text">
        <div className="set-title">{title}</div>
        {hint && <div className="set-hint">{hint}</div>}
      </div>
      {children && <div className="set-buttons">{children}</div>}
    </div>
  )
}

interface ChoiceProps<T extends string> {
  title: string
  hint?: string
  options: readonly T[]
  names: Record<T, string>
  value: T
  onChange: (value: T) => void
}

/** One of a few, all of them in sight. */
export function Choice<T extends string>({ title, hint, options, names, value, onChange }: ChoiceProps<T>) {
  return (
    <SettingRow title={title} hint={hint}>
      <div className="seg" role="group" aria-label={title}>
        {options.map((option) => (
          <button key={option} type="button" className="seg-btn" aria-pressed={option === value} onClick={() => onChange(option)}>
            {names[option]}
          </button>
        ))}
      </div>
    </SettingRow>
  )
}

interface ToggleProps {
  label: string
  hint?: string
  checked: boolean
  onChange: (checked: boolean) => void
}

/** The whole row switches. */
export function Toggle({ label, hint, checked, onChange }: ToggleProps) {
  return (
    <button type="button" role="switch" aria-checked={checked} className="set-row set-toggle" onClick={() => onChange(!checked)}>
      <span className="set-text">
        <span className="set-title">{label}</span>
        {hint && <span className="set-hint">{hint}</span>}
      </span>
      <span className="set-switch" aria-hidden="true" />
    </button>
  )
}
