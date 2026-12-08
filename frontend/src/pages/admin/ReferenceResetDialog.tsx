import { useState } from 'react'
import { IconAlert, IconX } from '../../components/icons'
import { cleanReason, countConfirmed, reasonProblem, REFERENCE_REASON_MAX } from '../../lib/referenceReset'

interface Props {
  /** One person's name — or null for everyone. */
  name: string | null
  /** How many people a reset of everyone touches (GET reference-photos/summary). */
  count: number
  busy: boolean
  error: string | null
  /** Shown above the form, e.g. «the number changed — confirm again». */
  notice: string | null
  onCancel: () => void
  onConfirm: (reason: string) => void
}

/**
 * «Referansı sıfırla» — one person, or everyone. The old picture is deleted for good, so it asks for a reason (kept in
 * the audit log with who, whose and when) and, for everyone, for the number of people to be typed back: a second,
 * deliberate confirmation rather than one OK on a browser dialog.
 */
export function ReferenceResetDialog({ name, count, busy, error, notice, onCancel, onConfirm }: Props) {
  const everyone = name === null
  const [reason, setReason] = useState('')
  const [touched, setTouched] = useState(false)
  // What was typed belongs to the number it was typed against: a new number (the server said it changed) needs a new
  // confirmation, so an answer typed for the old one counts for nothing.
  const [typed, setTyped] = useState<{ count: number; text: string }>({ count, text: '' })
  const typedText = typed.count === count ? typed.text : ''

  const problem = reasonProblem(reason)
  const confirmed = !everyone || countConfirmed(typedText, count)
  const canSend = !busy && problem === null && confirmed

  return (
    // No close on a backdrop click: a stray click, or a text selection dragged past the card, would throw away the
    // reason and the typed number. «Ləğv et» closes it.
    <div
      role="dialog"
      aria-modal="true"
      aria-labelledby="ref-reset-title"
      style={{
        position: 'fixed', inset: 0, background: 'rgba(0,0,0,0.6)', display: 'flex', alignItems: 'center',
        justifyContent: 'center', zIndex: 100, padding: 20,
      }}
    >
      <form
        className="card card-pad"
        style={{ maxWidth: 480, width: '100%' }}
        onSubmit={(e) => {
          e.preventDefault()
          setTouched(true)
          if (canSend) onConfirm(cleanReason(reason))
        }}
      >
        <div className="card-title" id="ref-reset-title">
          {everyone ? 'Bütün referansları sıfırla' : `Referansı sıfırla — ${name}`}
        </div>
        <p style={{ fontSize: 14, margin: '8px 0' }}>
          {everyone ? (
            <>
              <b>{count}</b> işçinin referans şəkli sıfırlanacaq. Köhnə şəkillər birdəfəlik silinir və geri qaytarılmır.
              Hər kəs növbəti dəfə öz telefonu ilə giriş edəndə yeni referans avtomatik yaranacaq.
            </>
          ) : (
            <>
              Köhnə şəkil birdəfəlik silinir və geri qaytarılmır. İşçi növbəti dəfə öz telefonu ilə giriş edəndə yeni
              referans avtomatik yaranacaq.
            </>
          )}
        </p>
        <p className="muted" style={{ fontSize: 12, margin: '0 0 12px' }}>
          Əməliyyat audit jurnalına yazılır: kim, kimin şəklini, nə vaxt və hansı səbəblə sıfırladı.
        </p>

        {notice && (
          <div className="fb fb-warn" style={{ marginBottom: 12 }}>
            <IconAlert />
            <span>{notice}</span>
          </div>
        )}

        <label className="form-label" htmlFor="ref-reset-reason">Səbəb</label>
        <textarea
          id="ref-reset-reason"
          className="inp"
          rows={3}
          value={reason}
          maxLength={REFERENCE_REASON_MAX + 100}
          placeholder="Məs.: ilk şəkildə adminin üzü düşüb"
          aria-invalid={touched && problem !== null}
          onChange={(e) => setReason(e.target.value)}
          onBlur={() => setTouched(true)}
          disabled={busy}
          autoFocus
        />
        {touched && problem && (
          <div className="field-err">
            <IconX />
            <span>{problem}</span>
          </div>
        )}

        {everyone && (
          <div style={{ marginTop: 12 }}>
            <label className="form-label" htmlFor="ref-reset-count">
              Təsdiq üçün işçi sayını yazın: <b>{count}</b>
            </label>
            <input
              id="ref-reset-count"
              className="inp"
              inputMode="numeric"
              autoComplete="off"
              value={typedText}
              onChange={(e) => setTyped({ count, text: e.target.value })}
              disabled={busy}
            />
          </div>
        )}

        {error && (
          <div className="fb fb-err" style={{ marginTop: 12 }}>
            <IconX />
            <span>{error}</span>
          </div>
        )}

        <div style={{ display: 'flex', gap: 8, justifyContent: 'flex-end', marginTop: 16 }}>
          <button type="button" className="btn" onClick={onCancel} disabled={busy}>
            Ləğv et
          </button>
          <button type="submit" className="btn btn-danger" disabled={!canSend}>
            {busy ? 'Sıfırlanır…' : everyone ? `${count} referansı sıfırla` : 'Sıfırla'}
          </button>
        </div>
      </form>
    </div>
  )
}
