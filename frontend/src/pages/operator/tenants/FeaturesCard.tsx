import { useState } from 'react'
import { setSuperTenantFeature, type SuperTenantDetail } from '../../../api/admin'

/**
 * «Funksiyalar» — the company's opt-in features (backend TenantFeatures.OptIn), one switch each.
 *
 * Off for every company until switched on here. A switch acts at once (no save button): the server refuses the
 * feature's endpoints from the next request, the company's screens follow on their next refresh, and nothing is
 * deleted when one is switched off. Every change is written to the console's audit and to the company's own.
 * Only an operator who manages companies may switch; anybody else sees the state.
 */
export function FeaturesCard({
  t,
  canManage,
  onChanged,
}: {
  t: SuperTenantDetail
  canManage: boolean
  onChanged: () => Promise<void> | void
}) {
  const [busy, setBusy] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const features = t.optInFeatures ?? []

  async function toggle(key: string, next: boolean) {
    if (!canManage || busy) return
    setBusy(key)
    setError(null)
    try {
      const { status, data } = await setSuperTenantFeature(t.id, key, next)
      if (status !== 200 || !data || 'error' in data) {
        setError(status === 403 ? 'Bu dəyişiklik üçün icazəniz yoxdur.' : 'Dəyişmək alınmadı. Yenidən cəhd edin.')
        return
      }
      await onChanged()
    } catch {
      setError('Bağlantı alınmadı. Yenidən cəhd edin.')
    } finally {
      setBusy(null)
    }
  }

  return (
    <div className="opx-card opx-card-pad">
      <h2 className="opx-card-t">Funksiyalar</h2>
      <p className="opx-card-s">Əlavə imkanlar — hər biri ayrıca açılır və bağlanır</p>
      {features.length === 0 ? (
        <p className="opx-card-s">Əlavə funksiya yoxdur.</p>
      ) : (
        <div className="opx-features" role="group" aria-label="Funksiyalar">
          {features.map((f) => {
            const id = `opx-feature-${f.key}`
            const pending = busy === f.key
            return (
              <div key={f.key} className="opx-feature">
                <div className="opx-feature-text">
                  <span id={`${id}-label`} className="opx-feature-t">{f.label}</span>
                  <span id={`${id}-desc`} className="opx-feature-s">{f.description}</span>
                </div>
                <span className={`opx-feature-state${f.enabled ? ' on' : ''}`}>{pending ? 'Saxlanılır…' : f.enabled ? 'Açıq' : 'Bağlı'}</span>
                <button
                  type="button"
                  role="switch"
                  aria-checked={f.enabled}
                  aria-labelledby={`${id}-label`}
                  aria-describedby={`${id}-desc`}
                  className={`opx-switch${f.enabled ? ' on' : ''}`}
                  disabled={!canManage || busy !== null}
                  title={canManage ? undefined : 'Funksiyaları yalnız şirkətləri idarə edən operator dəyişə bilər'}
                  onClick={() => void toggle(f.key, !f.enabled)}
                >
                  <span className="opx-switch-knob" aria-hidden="true" />
                </button>
              </div>
            )
          })}
        </div>
      )}
      {error && <p className="opx-modal-err" role="alert">{error}</p>}
      <p className="opx-card-s" style={{ marginTop: 12 }}>
        Bağlamaq məlumatı silmir: funksiya gizlənir, əvvəlki qeydlər və hesabatlar olduğu kimi qalır.
      </p>
    </div>
  )
}
