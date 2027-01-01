import { useId, useState, type FormEvent } from 'react'
import { createPortal } from 'react-dom'
import { changePassword } from '../../../api/auth'
import { useAuth } from '../../../auth/AuthContext'
import { useModal } from '../useModal'

interface Refusal {
  error?: string
  remaining?: number
  minutes?: number
}

/** The server counts wrong current PINs like wrong sign-ins, and says how many tries are left. */
function refusalText({ error, remaining, minutes }: Refusal): string {
  if (error === 'InvalidCurrentPassword') {
    return typeof remaining === 'number' ? `Cari PIN yanlışdır — ${remaining} cəhdiniz qaldı` : 'Cari PIN yanlışdır'
  }
  if (error === 'TooManyAttempts') return `Çox səhv cəhd oldu — ${minutes ?? 5} dəqiqə sonra yenidən yoxlayın`
  if (error === 'PinInvalid') return 'Yeni PIN düz 4 rəqəm olmalıdır'
  if (error === 'PinTooWeak') return 'Bu PIN çox sadədir — 1234, 0000, 1212 kimi PIN-lər qəbul edilmir'
  return 'PIN dəyişdirilmədi'
}

/**
 * Changing one's own PIN from the panel: the same request and the same rules as components/PinChangeSheet, which belongs
 * to the employee app and leads back to its menu. The answer carries a fresh token and retires every other one, so it is
 * saved at once; without that the next request would sign the person out.
 */
export function ChangePinDialog({ onClose, onChanged }: { onClose: () => void; onChanged: () => void }) {
  const { saveToken } = useAuth()
  const [current, setCurrent] = useState('')
  const [next, setNext] = useState('')
  const [repeated, setRepeated] = useState('')
  const [error, setError] = useState<string | null>(null)
  const [isSaving, setIsSaving] = useState(false)
  const box = useModal<HTMLFormElement>(() => { if (!isSaving) onClose() })

  async function submit(event: FormEvent) {
    event.preventDefault()
    if (!/^\d{4}$/.test(next)) { setError('Yeni PIN düz 4 rəqəm olmalıdır'); return }
    if (next !== repeated) { setError('Yeni PIN-lər uyğun gəlmir'); return }
    setError(null)
    setIsSaving(true)
    try {
      const { status, data } = await changePassword(current, next)
      if (status === 200 && data && 'token' in data) {
        saveToken(data.token)
        onChanged()
        onClose()
        return
      }
      setError(refusalText((data ?? {}) as Refusal))
    } catch {
      setError('Serverə qoşulmaq mümkün olmadı')
    }
    setIsSaving(false)
  }

  return createPortal(
    <div className="acc-modal-backdrop">
      <form ref={box} tabIndex={-1} className="acc-modal set-pin-dialog" role="dialog" aria-modal="true" aria-labelledby="set-pin-title" onSubmit={submit}>
        <h2 className="acc-modal-title" id="set-pin-title">PIN-i dəyiş</h2>
        {error && <p role="alert" className="set-error">{error}</p>}
        <PinField label="Cari PIN" value={current} onChange={setCurrent} autoComplete="current-password" autoFocus />
        <PinField label="Yeni PIN (4 rəqəm)" value={next} onChange={setNext} autoComplete="new-password" />
        <PinField label="Yeni PIN-i təkrarlayın" value={repeated} onChange={setRepeated} autoComplete="new-password" />
        <div className="acc-modal-foot">
          <button type="button" className="btn" disabled={isSaving} onClick={onClose}>Ləğv et</button>
          <button type="submit" className="btn btn-primary" disabled={isSaving}>{isSaving ? 'Yadda saxlanır…' : 'Yadda saxla'}</button>
        </div>
      </form>
    </div>,
    document.body,
  )
}

interface PinFieldProps {
  label: string
  value: string
  onChange: (value: string) => void
  autoComplete: string
  autoFocus?: boolean
}

function PinField({ label, value, onChange, autoComplete, autoFocus }: PinFieldProps) {
  const id = useId()
  return (
    <div>
      <label className="acc-label" htmlFor={id}>{label}</label>
      <input
        id={id}
        className="inp set-pin"
        type="password"
        inputMode="numeric"
        maxLength={4}
        required
        autoComplete={autoComplete}
        autoFocus={autoFocus}
        value={value}
        onChange={(event) => onChange(event.target.value.replace(/\D/g, '').slice(0, 4))}
      />
    </div>
  )
}
