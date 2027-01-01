import { useEffect, useState, type FormEvent } from 'react'
import { RowActions } from '../../components/RowActions'
import { formatCoord, isShortMapLink, parseCoords } from '../../lib/geoLink'
import { useNavigate } from 'react-router-dom'
import { useHolds, useScopedRole } from '../../auth/AccessContext'
import {
  createLocation,
  createSchedule,
  deleteLocation,
  getAdminLocations,
  getSchedules,
  setLocationActive,
  updateLocation,
  type AdminLocation,
  type LocationInput,
  type Schedule,
} from '../../api/admin'
import { IconCheck, IconMapPin, IconQr, IconTrash, IconX } from '../../components/icons'
import { LocationMapPicker } from '../../components/LocationMapPicker'
import { asAnswer } from '../../lib/asAnswer'
import { listFailureText } from '../../lib/listFailure'
import { locationInUseText, type LocationInUse } from '../../lib/deleteRefusal'
import { shiftParenLabel } from '../../lib/shiftLabel'

type FormState = {
  name: string
  latitude: string
  longitude: string
  radiusMeters: string
  shiftStart: string
  shiftEnd: string
  lateThresholdMinutes: string
  workDaysMask: number
  qrlessCheckIn: boolean
  requireGeofence: boolean
  /** «Ştat» as typed; empty = not set. */
  headcount: string
  /** «Mövcudluq yoxlaması» for everybody here: every N hours, 0 = off. */
  presenceEveryHours: number
}

// Index = JS Date.getDay() / .NET DayOfWeek (Sunday=0 ... Saturday=6) — same convention as the
// WorkDaysMask bit position, so no offset translation is needed anywhere.
const WEEKDAY_LABELS = ['Bazar', 'B.e', 'Ç.a', 'Çər', 'C.a', 'Cümə', 'Şən']
const DEFAULT_WORK_DAYS_MASK = 126 // every day except Sunday

const EMPTY: FormState = {
  name: '',
  latitude: '40.4093',
  longitude: '49.8671',
  radiusMeters: '150',
  shiftStart: '09:00',
  shiftEnd: '18:00',
  lateThresholdMinutes: '15',
  workDaysMask: DEFAULT_WORK_DAYS_MASK,
  qrlessCheckIn: false,
  requireGeofence: true,
  headcount: '',
  presenceEveryHours: 0,
}

const ERRORS: Record<string, string> = {
  NameRequired: 'Ad tələb olunur',
  HeadcountInvalid: 'Ştat 0 ilə 100 000 arasında olmalıdır',
  LatitudeOutOfRange: 'Enlik yanlışdır (-90 … 90)',
  LongitudeOutOfRange: 'Uzunluq yanlışdır (-180 … 180)',
  RadiusMustBePositive: 'Radius müsbət olmalıdır',
  LateThresholdNegative: 'Gecikmə həddi mənfi ola bilməz',
  ShiftStartInvalid: 'Növbə başlama vaxtı yanlışdır',
  ShiftEndInvalid: 'Növbə bitmə vaxtı yanlışdır',
  LocationInUse: 'Bu filial istifadə olunur — silinə bilməz',
  LocationNotFound: 'Filial tapılmadı',
  WorkDaysMaskInvalid: 'İş günləri seçimi yanlışdır',
  FaceMatchDisabled: 'Üz tanıma bu serverdə söndürülüb — QR-siz giriş açıla bilməz (selfi yeganə lövbərdir)',
  PresenceIntervalInvalid: 'Mövcudluq yoxlaması yalnız 2, 3 və ya 4 saatdan bir ola bilər',
  PresenceCadenceAdminOnly: 'Filialın mövcudluq yoxlamasını yalnız admin dəyişə bilər',
}

/** How often a branch may ask everybody (PresenceCheckRules.AllowedEveryHours on the server). */
const PRESENCE_EVERY_HOURS = [2, 3, 4]

export function LocationsPage() {
  // Admin's shape for the Company administrator, the narrowed one for everybody else in Enforced. Below,
  // each action asks for its own right: an observer sees the branches and touches none of them.
  const role = useScopedRole('locations.view')
  const isManager = role === 'Manager'
  const isAdmin = role === 'Admin'
  const mayEdit = useHolds('locations.update', true)
  const mayPrint = useHolds('locations.qr_print', true)
  // Pasting a map link beats typing two long decimals — see geoLink for the shapes Google produces.
  const [mapLink, setMapLink] = useState('')
  const [linkNote, setLinkNote] = useState<{ kind: 'ok' | 'err'; text: string } | null>(null)
  const navigate = useNavigate()
  const [rows, setRows] = useState<AdminLocation[]>([])
  const [form, setForm] = useState<FormState>(EMPTY)
  const [editingId, setEditingId] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [ok, setOk] = useState<string | null>(null)
  const [saving, setSaving] = useState(false)
  const [deletingId, setDeletingId] = useState<string | null>(null)
  const [copiedId, setCopiedId] = useState<string | null>(null)
  const [togglingId, setTogglingId] = useState<string | null>(null)
  // The form (with the big map) is hidden by default so the list is what you see first; "Əlavə et" or
  // a row's "Redaktə" opens it.
  const [showForm, setShowForm] = useState(false)

  // Schedule (qrafik) library — reusable shift templates. Picking one fills the shift fields; the
  // location still stores its own copy, so schedules are a convenience, not a live link.
  const [schedules, setSchedules] = useState<Schedule[]>([])
  const [selectedScheduleId, setSelectedScheduleId] = useState('') // controlled dropdown value
  const [newSchedule, setNewSchedule] = useState<{ open: boolean; name: string; start: string; end: string }>({
    open: false,
    name: '',
    start: '22:00',
    end: '06:00',
  })

  // The refusal used to go to `error`, which only the closed add/edit form shows — so it was never seen,
  // and the list read «Hələ filial yoxdur». It is the list's own row now.
  const [listFailed, setListFailed] = useState<number | null>(null)
  /** The first answer has not come yet: «Hələ filial yoxdur» would be a guess. */
  const [listing, setListing] = useState(true)
  async function refresh() {
    const { status, data } = await asAnswer(getAdminLocations())
    if (status === 200 && Array.isArray(data)) setRows(data)
    setListFailed(status === 200 ? null : status)
    setListing(false)
  }

  async function loadSchedules() {
    const { status, data } = await asAnswer(getSchedules())
    if (status === 200 && Array.isArray(data)) setSchedules(data)
  }

  useEffect(() => {
    void refresh()
    void loadSchedules()
  }, [])

  function applySchedule(s: Schedule) {
    setSelectedScheduleId(s.id)
    setForm((f) => ({
      ...f,
      shiftStart: s.shiftStart,
      shiftEnd: s.shiftEnd,
      lateThresholdMinutes: String(s.lateThresholdMinutes),
      workDaysMask: s.workDaysMask,
    }))
  }

  // Create a new schedule from the mini-form, then drop it into the picker AND select+apply it — so
  // "create a schedule" ends with that schedule chosen and its hours already filled in.
  async function createNewSchedule() {
    const name = newSchedule.name.trim()
    if (!name) {
      setError('Qrafikin adını yazın')
      return
    }
    const { status, data } = await asAnswer(createSchedule({
      name,
      shiftStart: newSchedule.start,
      shiftEnd: newSchedule.end,
      lateThresholdMinutes: Number(form.lateThresholdMinutes) || 15,
      workDaysMask: form.workDaysMask,
      // Created from a branch's own form, so it belongs to that branch — it carries that branch's
      // hours and days, and offering it to another site's staff would be offering them the wrong ones.
      // A shift meant for the whole company is made on the Növbələr page, where the branch is a choice.
      locationId: editingId,
      // A shift created from here is a plain weekly one; rotations are set on the Növbələr page.
      workCycleDays: null,
      workCycleOnDays: null,
      workCycleAnchor: null,
      // A shift created from a branch's form is one pair of times; per-day hours are set on the
      // Növbələr screen, where the whole week is in view.
      dayHours: {},
    }))
    if (status === 200 && data && !('error' in data) && 'id' in data) {
      const created = data as Schedule
      setSchedules((prev) => [...prev, created])
      applySchedule(created)
      setNewSchedule({ open: false, name: '', start: '22:00', end: '06:00' })
      setOk(`"${name}" qrafiki yaradıldı və seçildi`)
    } else {
      setError('Qrafik yaradılmadı')
    }
  }

  function set<K extends keyof FormState>(key: K, value: FormState[K]) {
    setForm((f) => ({ ...f, [key]: value }))
  }

  function toggleWorkDay(dayIndex: number) {
    setForm((f) => ({ ...f, workDaysMask: f.workDaysMask ^ (1 << dayIndex) }))
  }

  function startCreate() {
    setEditingId(null)
    setForm(EMPTY)
    setSelectedScheduleId('')
    setNewSchedule({ open: false, name: '', start: '22:00', end: '06:00' })
    setError(null)
    setOk(null)
    setShowForm(true)
  }

  function closeForm() {
    setEditingId(null)
    setForm(EMPTY)
    setSelectedScheduleId('')
    setShowForm(false)
    // A form given up takes its own message with it; the list below has a place for messages too.
    setError(null)
  }

  function startEdit(l: AdminLocation) {
    setEditingId(l.id)
    // The location holds its own hours (schedules are copy-templates), so no schedule is pre-selected;
    // its actual times show in the fields below.
    setSelectedScheduleId('')
    setForm({
      name: l.name,
      latitude: String(l.latitude),
      longitude: String(l.longitude),
      radiusMeters: String(l.radiusMeters),
      shiftStart: l.shiftStart,
      shiftEnd: l.shiftEnd,
      lateThresholdMinutes: String(l.lateThresholdMinutes),
      workDaysMask: l.workDaysMask,
      qrlessCheckIn: l.qrlessCheckIn,
      requireGeofence: l.requireGeofence,
      headcount: l.headcount ? String(l.headcount) : '',
      presenceEveryHours: l.presenceCheckEveryHours ?? 0,
    })
    setError(null)
    setOk(null)
    setShowForm(true)
    // The form is at the top of the page: from a low row it would open off-screen.
    window.scrollTo({ top: 0, behavior: 'smooth' })
  }

  async function onSubmit(e: FormEvent) {
    e.preventDefault()
    setError(null)
    setOk(null)
    setSaving(true)
    const payload: LocationInput = {
      name: form.name.trim(),
      latitude: Number(form.latitude),
      longitude: Number(form.longitude),
      radiusMeters: Number(form.radiusMeters),
      shiftStart: form.shiftStart,
      shiftEnd: form.shiftEnd,
      lateThresholdMinutes: Number(form.lateThresholdMinutes),
      workDaysMask: form.workDaysMask,
      qrlessCheckIn: form.qrlessCheckIn,
      requireGeofence: form.requireGeofence,
      // Empty field = clear it (0); the server keeps null for «not set».
      headcount: form.headcount.trim() === '' ? 0 : Math.max(0, Math.floor(Number(form.headcount)) || 0),
      // Admin only: anybody else's form leaves it as it is (omitted), whatever it shows.
      ...(isAdmin ? { presenceCheckEveryHours: form.presenceEveryHours } : {}),
    }
    const { status, data } = editingId
      ? await asAnswer(updateLocation(editingId, payload))
      : await asAnswer(createLocation(payload))
    setSaving(false)

    if (status === 200) {
      setOk(editingId ? 'Yeniləndi' : 'Filial əlavə olundu')
      closeForm()
      await refresh()
    } else if (data && typeof data === 'object' && 'error' in data) {
      setError(ERRORS[(data as { error: string }).error] ?? 'Yadda saxlanmadı')
    } else {
      setError('Yadda saxlanmadı')
    }
  }

  async function onDelete(l: AdminLocation) {
    if (!window.confirm(`"${l.name}" filialı silinsin?`)) return
    setError(null)
    setOk(null)
    setDeletingId(l.id)
    const { status, data } = await asAnswer(deleteLocation(l.id))
    setDeletingId(null)
    if (status === 200) {
      if (editingId === l.id) closeForm()
      await refresh()
    } else if (data && typeof data === 'object' && 'error' in data) {
      const d = data as { error: string } & LocationInUse
      setError(d.error === 'LocationInUse' ? locationInUseText(l.name, d) : ERRORS[d.error] ?? 'Silinmədi')
    } else {
      setError('Silinmədi')
    }
  }

  async function toggleActive(l: AdminLocation) {
    setError(null)
    setOk(null)
    setTogglingId(l.id)
    const { status } = await asAnswer(setLocationActive(l.id, !l.isActive))
    setTogglingId(null)
    if (status === 200) {
      setOk(l.isActive ? 'Filial deaktiv edildi' : 'Filial aktiv edildi')
      await refresh()
    } else {
      setError('Status dəyişmədi')
    }
  }

  async function copyKioskLink(l: AdminLocation) {
    const url = `${window.location.origin}/kiosk/${l.id}`
    try {
      await navigator.clipboard.writeText(url)
      setCopiedId(l.id)
      setTimeout(() => setCopiedId((c) => (c === l.id ? null : c)), 2000)
    } catch {
      // Clipboard blocked (e.g. non-secure context) — show the link so it can be copied by hand.
      window.prompt('Kiosk linki (kopyalayın):', url)
    }
  }

  const mapLat = Number(form.latitude)
  const mapLng = Number(form.longitude)

  return (
    <div>
      <div className="fb" style={{ marginBottom: 16, background: 'var(--c50, #f6f8f4)', color: 'var(--c500)' }}>
        <IconQr />
        <span>
          <b>Kiosk</b> — filialda fırlanan QR göstərən ekran (giriş tələb etmir). Cədvəldəki{' '}
          <b>Kiosk</b> düyməsi ilə açıb tablet/monitorda tam ekran işlədin; işçilər öz telefonu ilə skan edir.
        </span>
      </div>

      <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', marginBottom: 12, gap: 12, flexWrap: 'wrap' }}>
        <div className="card-title" style={{ marginBottom: 0 }}>{rows.length > 0 && `${rows.length} filial`}</div>
        {/* Adding a branch is 5 ₼ a month on the customer's bill, so it belongs to whoever pays it.
            A manager edits the branches they already have — which is the half they actually know. */}
        {!isManager && (
          <button className="btn btn-primary" onClick={showForm ? closeForm : startCreate}>
            {showForm ? 'Ləğv et' : '＋ Filial əlavə et'}
          </button>
        )}
      </div>

      {showForm && (
      <form onSubmit={onSubmit} className="card card-pad" style={{ marginBottom: 16, maxWidth: 760 }}>
        <div style={{ fontWeight: 700, color: 'var(--c900)', marginBottom: 14, display: 'flex', alignItems: 'center', gap: 8 }}>
          <IconMapPin />
          {editingId ? 'Filialı redaktə et' : 'Yeni filial'}
        </div>

        {error && (
          <div className="fb fb-err" style={{ marginBottom: 14 }}>
            <IconX />
            <span>{error}</span>
          </div>
        )}
        {ok && (
          <div className="fb fb-ok" style={{ marginBottom: 14 }}>
            <IconCheck />
            <span>{ok}</span>
          </div>
        )}

        <div className="form-row">
          <label className="form-label">Ad</label>
          <input className="inp" required value={form.name} onChange={(e) => set('name', e.target.value)} placeholder="məs. Baş ofis" />
        </div>

        <div className="form-row">
          <label className="form-label">Xəritə linki (istəyə bağlı)</label>
          <p className="muted" style={{ fontSize: 12, marginTop: -4, marginBottom: 8 }}>
            Google Maps-də yeri tapıb linki buraya yapışdırın — koordinat özü dolacaq. Koordinatın
            özünü (40.396690, 49.865642) yapışdırmaq da olar.
          </p>
          <input
            className="inp"
            value={mapLink}
            placeholder="https://www.google.com/maps?q=40.396690,49.865642"
            onChange={(e) => {
              const text = e.target.value
              setMapLink(text)
              if (!text.trim()) {
                setLinkNote(null)
                return
              }
              const coords = parseCoords(text)
              if (coords) {
                set('latitude', formatCoord(coords.lat))
                set('longitude', formatCoord(coords.lng))
                setLinkNote({ kind: 'ok', text: `Koordinat götürüldü: ${formatCoord(coords.lat)}, ${formatCoord(coords.lng)} — xəritədə yoxlayın.` })
              } else if (isShortMapLink(text)) {
                // A short link is a redirect with no coordinates in it, and the browser cannot follow
                // it from here — so say exactly what to do instead of "invalid".
                setLinkNote({
                  kind: 'err',
                  text: 'Bu qısa linkdir. Onu brauzerdə açın, açılan tam ünvanı kopyalayıb buraya yapışdırın.',
                })
              } else {
                setLinkNote({ kind: 'err', text: 'Linkdə koordinat tapılmadı — xəritədən yeri seçin və ya koordinatı əl ilə yazın.' })
              }
            }}
          />
          {linkNote && (
            <p
              className="muted"
              style={{ fontSize: 12, marginTop: 6, color: linkNote.kind === 'ok' ? 'var(--ok-t)' : 'var(--bad-t)' }}
            >
              {linkNote.text}
            </p>
          )}
        </div>

        <div className="form-row">
          <label className="form-label">Yer və radius</label>
          <p className="muted" style={{ fontSize: 12, marginTop: -4, marginBottom: 8 }}>
            Xəritədə iş yerinin üstünə klikləyin — koordinat avtomatik dolur. Dairə "check-in qəbul
            olunan" sahəni göstərir. İstəsəniz koordinatı aşağıda əl ilə də yaza bilərsiniz.
          </p>
          {Number.isFinite(mapLat) && Number.isFinite(mapLng) && (
            <LocationMapPicker
              latitude={mapLat}
              longitude={mapLng}
              radiusMeters={Number(form.radiusMeters) || 0}
              onPick={(lat, lng) => {
                set('latitude', lat.toFixed(6))
                set('longitude', lng.toFixed(6))
              }}
            />
          )}
        </div>

        <div className="form-row cols2">
          <div>
            <label className="form-label">Enlik (latitude)</label>
            <input className="inp" type="number" step="any" required value={form.latitude} onChange={(e) => set('latitude', e.target.value)} />
          </div>
          <div>
            <label className="form-label">Uzunluq (longitude)</label>
            <input className="inp" type="number" step="any" required value={form.longitude} onChange={(e) => set('longitude', e.target.value)} />
          </div>
        </div>

        <div className="form-row cols2">
          <div>
            <label className="form-label">Radius (metr)</label>
            <input className="inp" type="number" min="1" required value={form.radiusMeters} onChange={(e) => set('radiusMeters', e.target.value)} />
          </div>
          <div>
            <label className="form-label">Gecikmə həddi (dəqiqə)</label>
            <input className="inp" type="number" min="0" required value={form.lateThresholdMinutes} onChange={(e) => set('lateThresholdMinutes', e.target.value)} />
          </div>
        </div>

        <div className="form-row cols2">
          <div>
            <label className="form-label" htmlFor="loc-headcount">Ştat (işçi yeri)</label>
            <input
              id="loc-headcount"
              className="inp"
              type="number"
              min="0"
              max="100000"
              inputMode="numeric"
              placeholder="Təyin edilməyib"
              value={form.headcount}
              onChange={(e) => set('headcount', e.target.value)}
            />
          </div>
          <p className="muted" style={{ fontSize: 12, alignSelf: 'end', margin: '0 0 8px' }}>
            Gündəlik rəhbərlik hesabatında vakant yer = ştat − filialdakı işçi sayı. Boş qalsa, vakant göstərilmir.
          </p>
        </div>

        {/* Schedule picker — pick a saved template to fill the hours, or create a new one which then
            drops into the picker already selected. Templates only; the location keeps its own copy. */}
        <div style={{ marginBottom: 12 }}>
          <label className="form-label">Qrafik</label>
          <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap', alignItems: 'center' }}>
            <select
              className="inp"
              style={{ flex: '1 1 220px' }}
              value={selectedScheduleId}
              onChange={(e) => {
                const s = schedules.find((x) => x.id === e.target.value)
                if (s) applySchedule(s)
                else setSelectedScheduleId('')
              }}
            >
              <option value="">Qrafik seçin…</option>
              {schedules.map((s) => (
                <option key={s.id} value={s.id}>
                  {s.isOvernight ? '🌙 ' : ''}{shiftParenLabel(s)}
                </option>
              ))}
            </select>
            <button
              type="button"
              className="btn btn-sm"
              onClick={() => setNewSchedule((n) => ({ ...n, open: !n.open }))}
            >
              {newSchedule.open ? 'Ləğv et' : '＋ Yeni qrafik'}
            </button>
          </div>

          {/* Inline create form: name + hours. On save it appears in the dropdown, selected. */}
          {newSchedule.open && (
            <div className="card card-pad" style={{ marginTop: 8, background: 'var(--c50)' }}>
              <div className="form-row cols2">
                <div style={{ gridColumn: '1 / -1' }}>
                  <label className="form-label">Qrafikin adı</label>
                  <input
                    className="inp"
                    placeholder="məs. Gecə növbəsi, Qısa gün"
                    value={newSchedule.name}
                    onChange={(e) => setNewSchedule((n) => ({ ...n, name: e.target.value }))}
                  />
                </div>
              </div>
              <div className="form-row cols2">
                <div>
                  <label className="form-label">Başlama</label>
                  <input className="inp" type="time" value={newSchedule.start} onChange={(e) => setNewSchedule((n) => ({ ...n, start: e.target.value }))} />
                </div>
                <div>
                  <label className="form-label">Bitmə</label>
                  <input className="inp" type="time" value={newSchedule.end} onChange={(e) => setNewSchedule((n) => ({ ...n, end: e.target.value }))} />
                </div>
              </div>
              {newSchedule.end < newSchedule.start && (
                <div className="muted" style={{ fontSize: 11, color: 'var(--leaf-d)' }}>
                  🌙 Gecə növbəsi (gecə yarısını keçir)
                </div>
              )}
              <button type="button" className="btn btn-sm btn-primary" style={{ marginTop: 10 }} onClick={() => void createNewSchedule()}>
                Qrafiki yarat
              </button>
            </div>
          )}

          <div className="muted" style={{ fontSize: 11, marginTop: 4 }}>
            Qrafik seçmək saatları doldurur; istəsəniz aşağıda dəyişə bilərsiniz. Qrafiki dəyişmək köhnə
            filiallara təsir etmir.
          </div>
        </div>

        <div className="form-row cols2">
          <div>
            <label className="form-label">Növbə başlama</label>
            <input className="inp" type="time" required value={form.shiftStart} onChange={(e) => set('shiftStart', e.target.value)} />
          </div>
          <div>
            <label className="form-label">Növbə bitmə</label>
            <input className="inp" type="time" required value={form.shiftEnd} onChange={(e) => set('shiftEnd', e.target.value)} />
          </div>
        </div>
        {/* Overnight shift = end earlier than start; the system detects and handles it automatically. */}
        {form.shiftEnd < form.shiftStart && (
          <div className="hint" style={{ color: 'var(--leaf-d)', fontSize: 12, marginTop: -6 }}>
            🌙 Gecə növbəsi: bitmə başlanğıcdan tezdir, yəni növbə gecə yarısını keçir (məs. 22:00–06:00).
            Səhər çıxışı avtomatik dünənki növbəni bağlayacaq.
          </div>
        )}

        <div className="form-row">
          <label className="form-label">İş günləri</label>
          <p className="muted" style={{ fontSize: 12, marginTop: -4, marginBottom: 8 }}>
            İşarələnməmiş günlərdə giriş olmasa "Qayıb" yox, "İstirahət" göstərilir.
          </p>
          <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
            {WEEKDAY_LABELS.map((label, i) => {
              const active = (form.workDaysMask & (1 << i)) !== 0
              return (
                <button
                  key={i}
                  type="button"
                  onClick={() => toggleWorkDay(i)}
                  className="btn btn-sm"
                  style={active ? { background: 'var(--leaf)', borderColor: 'var(--leaf)', color: '#fff' } : undefined}
                >
                  {label}
                </button>
              )
            })}
          </div>
        </div>

        {/* The poster's absence is a fact about the PLACE, so it is set here and not on each person:
            everyone posted to this branch checks in the same way, and a new hire inherits it. */}
        <div className="form-row">
          <label className="form-label" style={{ display: 'flex', alignItems: 'center', gap: 8, cursor: 'pointer' }}>
            <input
              type="checkbox"
              checked={form.qrlessCheckIn}
              onChange={(e) => setForm((f) => ({ ...f, qrlessCheckIn: e.target.checked }))}
            />
            QR posteri yoxdur — işçilər üz və GPS ilə giriş edir
          </label>
          <p className="muted" style={{ fontSize: 12, marginTop: 4 }}>
            Poster asmağa yer olmayan filial üçün (yol boyu ərazi, stadion ətrafı). Bu filialın işçiləri ana
            ekranda «Giriş et»ə toxunur: selfi çəkilir, üz etalon şəkillə tutuşdurulur, GPS filialın radiusu ilə
            yoxlanır və giriş adi qaydada qeydə alınır. Uyğunsuzluq girişi dayandırmır — lövhədə qırmızı
            işarələnir.
          </p>
        </div>

        {/* The wall, and the reason to take it down: a site nobody has ever clocked in at gives you
            no positions to size a circle from, and the circle is what stops them producing any. */}
        <div className="form-row">
          <label className="form-label" style={{ display: 'flex', alignItems: 'center', gap: 8, cursor: 'pointer' }}>
            <input
              type="checkbox"
              checked={!form.requireGeofence}
              onChange={(e) => setForm((f) => ({ ...f, requireGeofence: !e.target.checked }))}
            />
            GPS divarını söndür — giriş rədd edilməsin, yalnız ölçülsün
          </label>
          <p className="muted" style={{ fontSize: 12, marginTop: 4 }}>
            Radiusdan kənarda olan giriş <b>rədd edilmir</b>, qeydə alınır və yeri «Problemlər»
            xəritəsində göstərilir. Yeni və ya yeri dəqiq bilinməyən filial üçün: bir neçə gün
            topla, işçilərin harada dayandığını xəritədə gör, radiusu ona görə düzəlt və divarı
            geri qaldır.
            {!form.requireGeofence && form.qrlessCheckIn && (
              <><br /><b style={{ color: 'var(--danger, #b91c1c)' }}>Diqqət:</b> QR posteri də yoxdur,
              GPS divarı da sönülüdür — bu filialda yerlə bağlı heç bir yoxlama qalmır, yeganə lövbər
              selfi və üz tanımadır.</>
            )}
          </p>
        </div>

        {/* Asked of everybody at the place, like the poster's absence above — set once here, inherited by a
            new hire. The per-person switch on the employee's profile still works on its own. */}
        <div className="form-row">
          <label className="form-label" htmlFor="loc-presence">Mövcudluq yoxlaması</label>
          <select
            id="loc-presence"
            className="inp"
            value={form.presenceEveryHours}
            disabled={!isAdmin}
            onChange={(e) => setForm((f) => ({ ...f, presenceEveryHours: Number(e.target.value) }))}
          >
            <option value={0}>Söndürülüb</option>
            {PRESENCE_EVERY_HOURS.map((h) => (
              <option key={h} value={h}>Hər {h} saatdan bir</option>
            ))}
          </select>
          <p className="muted" style={{ fontSize: 12, marginTop: 4 }}>
            Bu filialda giriş etmiş hər kəsdən iş günü ərzində təxminən seçilən saatdan bir, təsadüfi anda yerini
            təsdiqləməsi istənir (telefona bildiriş gəlir, 15 dəqiqə vaxt var). Girişdən sonrakı və növbə bitməzdən
            əvvəlki 20 dəqiqədə soruşulmur. Filialdan kənarda cavab versə, menecerə bildiriş gəlir. Giriş, saat və
            maaşa heç nə təsir etmir.
            {!isAdmin && <><br />Bu ayarı yalnız admin dəyişə bilər.</>}
          </p>
        </div>

        <div style={{ display: 'flex', gap: 8 }}>
          <button type="submit" className="btn btn-primary" disabled={saving}>
            <IconCheck />
            {saving ? 'Yadda saxlanır…' : editingId ? 'Yadda saxla' : 'Əlavə et'}
          </button>
          <button type="button" className="btn" onClick={closeForm} disabled={saving}>
            Ləğv et
          </button>
        </div>
      </form>
      )}

      {/* The answer to a row's own menu («Sil», «Deaktiv et»): the form, which shows them otherwise, is closed then. */}
      {!showForm && error && <div className="fb fb-err" style={{ marginBottom: 14 }}><IconX /><span>{error}</span></div>}
      {!showForm && ok && <div className="fb fb-ok" style={{ marginBottom: 14 }}><IconCheck /><span>{ok}</span></div>}

      <div className="tbl-wrap tbl-cards">
        <table>
          <thead>
            <tr>
              <th>Ad</th>
              <th>Koordinat</th>
              <th className="num">Radius</th>
              <th>Növbə</th>
              <th className="num">Gecikmə həddi</th>
              <th>Status</th>
              <th style={{ textAlign: 'right' }}>Əməliyyat</th>
            </tr>
          </thead>
          <tbody>
            {rows.map((l) => (
              <tr key={l.id} style={{ opacity: l.isActive ? 1 : 0.55 }}>
                <td data-label="Ad" style={{ fontWeight: 700, color: 'var(--c900)' }}>{l.name}</td>
                <td data-label="Koordinat" className="mono">{l.latitude.toFixed(4)}, {l.longitude.toFixed(4)}</td>
                <td data-label="Radius" className="num mono">{l.radiusMeters} m</td>
                <td data-label="Növbə" className="mono">{l.shiftStart}–{l.shiftEnd}</td>
                <td data-label="Gecikmə" className="num mono">{l.lateThresholdMinutes} dəq</td>
                <td data-label="Status">
                  <span className={`badge ${l.isActive ? 'b-present' : 'b-absent'}`}>{l.isActive ? 'Aktiv' : 'Deaktiv'}</span>
                </td>
                <td data-label="">
                  {/* "Çap üçün QR" stays out front — a poster on a wall is what a location is for.
                      The rest folds into the ⋯ menu; see RowActions for why six buttons a row was
                      worse than none. */}
                  <div style={{ display: 'flex', justifyContent: 'flex-end' }}>
                    <RowActions
                      primary={
                        l.isActive && mayPrint
                          ? {
                              label: 'Çap üçün QR',
                              icon: <IconQr />,
                              onClick: () => navigate(`/admin/locations/${l.id}/print-qr`),
                              title: 'Çap üçün sabit QR (PNG/PDF)',
                            }
                          : undefined
                      }
                      actions={[
                        {
                          label: 'Kiosk aç',
                          icon: <IconQr />,
                          hidden: !l.isActive || !mayPrint,
                          onClick: () => window.open(`/kiosk/${l.id}`, '_blank', 'noopener,noreferrer'),
                          title: 'Bu filialın kiosk QR ekranını yeni tabda aç',
                        },
                        {
                          label: copiedId === l.id ? 'Kopyalandı ✓' : 'Linki kopyala',
                          hidden: !l.isActive || !mayPrint,
                          onClick: () => copyKioskLink(l),
                          title: 'Kiosk linkini kopyala',
                        },
                        {
                          label: l.isActive ? 'Deaktiv et' : 'Aktiv et',
                          disabled: togglingId === l.id,
                          hidden: isManager,
                          onClick: () => toggleActive(l),
                          title: l.isActive ? 'Kiosku dayandır (məlumat silinmir)' : 'Yenidən aktiv et',
                        },
                        { label: 'Redaktə', hidden: !mayEdit, onClick: () => startEdit(l) },
                        {
                          // Deleting a branch is not a manager's call, and neither is adding one: a
                          // branch is 5 ₼ a month on the customer's bill, so the count of them belongs
                          // to whoever pays it.
                          label: 'Sil',
                          icon: <IconTrash />,
                          danger: true,
                          hidden: isManager,
                          disabled: deletingId === l.id,
                          onClick: () => onDelete(l),
                        },
                      ]}
                    />
                  </div>
                </td>
              </tr>
            ))}
            {rows.length === 0 && (
              <tr>
                <td colSpan={7} className="muted" style={{ textAlign: 'center', padding: 28 }}>
                  {listing ? <span className="panel-wait">Yüklənir…</span> : listFailed != null ? listFailureText(listFailed) : 'Hələ filial yoxdur — «Filial əlavə et» ilə başlayın'}
                </td>
              </tr>
            )}
          </tbody>
        </table>
      </div>
    </div>
  )
}
