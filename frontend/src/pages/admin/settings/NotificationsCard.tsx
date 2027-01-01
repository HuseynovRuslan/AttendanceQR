import { useEffect, useState } from 'react'
import { Link } from 'react-router-dom'
import { getPreferences, savePreferences, type Channels, type NotificationPreferences } from '../../../api/notificationCenter'
import { useLeaveGuard } from '../../../lib/useLeaveGuard'
import { draftOf, ERRORS, sameDraft, type Draft } from '../../NotificationSettingsPage'
import { useModal } from '../useModal'
import { BranchChoice } from './BranchChoice'
import { DeviceNotifications } from './DeviceNotifications'
import { Toggle } from './parts'

const OFFLINE = 'Yadda saxlanmadı. İnternet bağlantısını yoxlayıb yenidən cəhd edin.'
const REFUSALS: Record<string, string> = { ...ERRORS, NoBranchSelected: 'Ən azı bir filial seçin və ya «Hamısı»nı seçin.' }

/**
 * What the person wants to hear about the people they may see. Kept on the server, the same settings as «Bildiriş
 * ayarları» of the employee app (pages/NotificationSettingsPage), and checked there again when saved. Somebody who may
 * see nobody's attendance has only the switch of this browser.
 */
export function NotificationsCard() {
  const [saved, setSaved] = useState<NotificationPreferences | null>(null)
  const [hasFailed, setHasFailed] = useState(false)

  async function load() {
    setHasFailed(false)
    const { status, data } = await getPreferences().catch(() => ({ status: 0, data: null }))
    if (status === 200 && data) setSaved(data)
    else setHasFailed(true)
  }
  useEffect(() => { void load() }, [])

  return (
    <section className="card card-pad" id="bildirisler" aria-labelledby="set-notifications">
      <h2 className="card-title" id="set-notifications">Bildirişlər</h2>
      <DeviceNotifications />
      {!saved && !hasFailed && <p className="set-hint set-wait">Yüklənir…</p>}
      {hasFailed && (
        <p role="alert" className="set-error">
          Bildiriş seçimləri yüklənmədi. <button type="button" className="btn btn-sm" onClick={() => void load()}>Yenidən yüklə</button>
        </p>
      )}
      {saved?.eligible && <AttendanceNotifications saved={saved} onSaved={setSaved} />}
    </section>
  )
}

function AttendanceNotifications({ saved, onSaved }: { saved: NotificationPreferences; onSaved: (saved: NotificationPreferences) => void }) {
  const [draft, setDraft] = useState(() => draftOf(saved))
  const [isSaving, setIsSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [isJustSaved, setIsJustSaved] = useState(false)
  const isDirty = !sameDraft(draft, draftOf(saved))
  const isAnythingOn = Object.values(draft.types).some(Boolean)
  // A choice of branches made earlier stays on the page even if one branch is left: otherwise there is nothing to correct it with.
  const hasBranchChoice = saved.branches.length > 1 || draft.branchMode === 'selected'
  const guard = useLeaveGuard(isDirty)
  const change = (part: Partial<Draft>) => setDraft({ ...draft, ...part })

  async function save(): Promise<boolean> {
    setIsSaving(true)
    setIsJustSaved(false)
    setError(null)
    const { status, data } = await savePreferences({
      category: saved.category,
      enabledTypes: Object.keys(draft.types).filter((key) => draft.types[key]),
      branchMode: draft.branchMode,
      locationIds: draft.branchMode === 'selected' ? draft.locationIds : [],
      ...draft.channels,
    }).catch(() => ({ status: 0, data: null }))
    setIsSaving(false)
    if (status === 200 && data && 'types' in data) {
      setDraft(draftOf(data))
      onSaved(data)
      setIsJustSaved(true)
      return true
    }
    setError(REFUSALS[data && 'error' in data ? String(data.error) : ''] ?? OFFLINE)
    return false
  }

  async function saveAndLeave() {
    if (await save()) guard.leave()
    else guard.stay()
  }

  return (
    <>
      <h3 className="set-subtitle">Davamiyyət bildirişləri</h3>
      {saved.types.map(({ key, label, description }) => (
        <Toggle key={key} label={label} hint={description} checked={!!draft.types[key]} onChange={(isOn) => change({ types: { ...draft.types, [key]: isOn } })} />
      ))}
      {isAnythingOn && hasBranchChoice && <BranchChoice branches={saved.branches} isCompanyWide={saved.companyWide} draft={draft} onChange={change} />}
      {isAnythingOn && <ChannelToggles channels={draft.channels} onChange={(channels) => change({ channels })} />}
      {error && <p role="alert" className="set-error">{error}</p>}
      <div className="set-buttons set-save">
        <button type="button" className="btn btn-primary" disabled={!isDirty || isSaving} onClick={() => void save()}>{isSaving ? 'Yadda saxlanır…' : 'Yadda saxla'}</button>
        {isDirty && <button type="button" className="btn" disabled={isSaving} onClick={() => { setDraft(draftOf(saved)); setError(null) }}>Ləğv et</button>}
        <Link className="btn btn-ghost" to="/admin/notifications">Bildiriş mərkəzi</Link>
      </div>
      <p role="status" className="set-done">{isJustSaved && !isDirty && 'Yadda saxlanıldı'}</p>
      {guard.pending && <LeaveDialog isSaving={isSaving} onSave={() => void saveAndLeave()} onLeave={guard.leave} onStay={guard.stay} />}
    </>
  )
}

function ChannelToggles({ channels, onChange }: { channels: Channels; onChange: (channels: Channels) => void }) {
  return (
    <>
      <h3 className="set-subtitle">Bildiriş kanalları</h3>
      <Toggle label="Tətbiqdaxili bildirişlər" hint="Bildiriş mərkəzində tarixçə saxlanılır, oxunmamışların sayı görünür." checked={channels.inApp} onChange={(inApp) => onChange({ ...channels, inApp })} />
      <Toggle label="Mobil push bildirişləri" hint="Telefona bildiriş gəlir. Çox sayda olanda bir xülasə kimi göndərilir." checked={channels.push} onChange={(push) => onChange({ ...channels, push })} />
      <Toggle label="Veb admin panel bildirişləri" hint="Panel açıq olanda yeni bildiriş dərhal ekranda görünür." checked={channels.web} onChange={(web) => onChange({ ...channels, web })} />
    </>
  )
}

interface LeaveDialogProps {
  isSaving: boolean
  onSave: () => void
  onLeave: () => void
  onStay: () => void
}

function LeaveDialog({ isSaving, onSave, onLeave, onStay }: LeaveDialogProps) {
  const box = useModal<HTMLDivElement>(onStay)
  return (
    <div className="acc-modal-backdrop">
      <div ref={box} tabIndex={-1} className="acc-modal" role="alertdialog" aria-modal="true" aria-labelledby="set-leave-title" aria-describedby="set-leave-text">
        <h2 className="acc-modal-title" id="set-leave-title">Dəyişikliklər yadda saxlanmayıb</h2>
        <p className="acc-modal-detail" id="set-leave-text">Səhifədən çıxsanız, bildiriş seçimlərində etdiyiniz dəyişikliklər itəcək.</p>
        <div className="acc-modal-foot">
          <button type="button" className="btn" disabled={isSaving} onClick={onStay}>Səhifədə qal</button>
          <button type="button" className="btn btn-outline-danger" disabled={isSaving} onClick={onLeave}>Saxlamadan çıx</button>
          <button type="button" className="btn btn-primary" disabled={isSaving} onClick={onSave}>{isSaving ? 'Yadda saxlanır…' : 'Saxla və çıx'}</button>
        </div>
      </div>
    </div>
  )
}
