import { Fragment, useEffect, useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import { EmployeeLink } from '../../components/EmployeeLink'
import {
  createSchedule,
  getAdminLocations,
  deleteSchedule,
  getAllEmployees,
  getSchedules,
  updateSchedule,
  type AdminEmployeeRow,
  type Schedule,
  type ScheduleInput,
} from '../../api/admin'
import {
  createManagerSchedule,
  deleteManagerSchedule,
  getManagerEmployees,
  getManagerSchedules,
  updateManagerSchedule,
} from '../../api/manager'
import { useHolds, useScopedRole } from '../../auth/AccessContext'
import { WorkCyclePicker, NO_CYCLE, type WorkCycleValue } from '../../components/WorkCyclePicker'
import { IconCheck, IconTrash, IconX } from '../../components/icons'
import { asAnswer } from '../../lib/asAnswer'
import { listFailureText } from '../../lib/listFailure'
import { ShiftPlanner } from './shiftPlan/ShiftPlanner'

/**
 * Named shifts ("Növbələr") — hours, working days and an optional rotation, defined once and assigned
 * to employees from their own page.
 *
 * Worth its own screen because the alternative is what production actually had: shifts buried in the
 * location form, three companies each with a "Gecə növbəsi" row saying 22:00–06:00 while the eight
 * people working nights were on 21:00–07:00, and a duplicate "gece" nobody noticed. A library you
 * cannot see all of drifts from the thing it describes.
 *
 * Shared by admins and managers — a manager is usually the one who knows what hours their crews
 * actually work, and only being able to report a wrong shift rather than fix it is how the old
 * library drifted in the first place. The endpoints differ: a manager's edit is refused server-side
 * once anyone outside their branches is on the shift, since editing re-judges their past days too.
 */

const DAYS = ['B.e', 'Ç.a', 'Ç', 'C.a', 'C', 'Ş', 'B'] // Monday-first for reading; bit index below
const BIT = [1, 2, 3, 4, 5, 6, 0] // .NET DayOfWeek: Sunday = 0

const ERRORS: Record<string, string> = {
  ScheduleUsedOutsideBranch: 'Bu növbədə başqa filialın işçiləri var — dəyişiklik yalnız admin tərəfindən edilə bilər',
  ScheduleInUse: 'Bu növbədə işçi var — silmək olmaz',
  NameRequired: 'Ad tələb olunur',
  ShiftStartInvalid: 'Başlama saatı düzgün deyil',
  ShiftEndInvalid: 'Bitmə saatı düzgün deyil',
  LateThresholdNegative: 'Gecikmə həddi mənfi ola bilməz',
  WorkCycleDaysInvalid: 'Dövrə 2–28 gün aralığında olmalıdır',
  WorkCycleOnDaysInvalid: 'İş günlərinin sayı dövrədən az olmalıdır',
  WorkCycleAnchorRequired: 'Dövrə üçün işlədiyi bir gün seçilməlidir',
  ScheduleNotFound: 'Növbə tapılmadı',
  FlexibleNormTooLarge: 'Norma çox böyükdür — gün üçün ən çox 24, həftə üçün ən çox 168 saat',
  FlexibleNormNegative: 'Norma mənfi ola bilməz',
  FlexibleNormPeriodInvalid: 'Norma gün və ya həftə üçün olmalıdır',
}

type NormKind = 'none' | 'day' | 'week'

/** «norma 8 saat/gün», «norma 40 saat/həftə», «normasız» — how a flexible shift's norm reads in the list. */
function normLabel(s: Pick<Schedule, 'flexibleNormMinutes' | 'flexibleNormPeriod'>): string {
  if (!s.flexibleNormMinutes) return 'normasız'
  const h = Math.round((s.flexibleNormMinutes / 60) * 100) / 100
  return `norma ${String(h).replace('.', ',')} saat/${s.flexibleNormPeriod === 'week' ? 'həftə' : 'gün'}`
}

type FormState = {
  name: string
  /** '' = a shift the whole company shares. */
  locationId: string
  shiftStart: string
  shiftEnd: string
  /** A day worked in TWO stretches. '' on both when the day is one stretch, which is almost always. */
  secondShiftStart: string
  secondShiftEnd: string
  lateThresholdMinutes: string
  workDaysMask: number
  cycle: WorkCycleValue
  /** Days whose hours differ, keyed by .NET day number as a string ("0" = Sunday … "6" = Saturday). */
  dayHours: Record<string, { start: string; end: string }>
  /** «Elastik qrafik» — no hours; see Schedule.isFlexible. */
  flexible: boolean
  normKind: NormKind
  /** Hours, as typed («8», «7,5»). */
  normHours: string
}

const EMPTY: FormState = {
  name: '',
  locationId: '',
  shiftStart: '09:00',
  shiftEnd: '18:00',
  secondShiftStart: '',
  secondShiftEnd: '',
  lateThresholdMinutes: '15',
  workDaysMask: 126,
  cycle: NO_CYCLE,
  dayHours: {},
  flexible: false,
  normKind: 'none',
  normHours: '8',
}

function ShiftTemplates() {
  // The shifts' shape by «schedules.view» — in Enforced the narrowed one for anybody but the Company
  // administrator; the writes are «schedules.manage» (see mayManage below).
  const role = useScopedRole('schedules.view')
  const mayManage = useHolds('schedules.manage', true)
  const [branches, setBranches] = useState<{ id: string; name: string }[]>([])
  const isManager = role === 'Manager'
  // Same screen, different surface: a manager's writes are scope-checked server-side.
  const api = isManager
    ? {
        list: getManagerSchedules,
        staff: getManagerEmployees,
        create: createManagerSchedule,
        update: updateManagerSchedule,
        remove: deleteManagerSchedule,
      }
    : {
        list: getSchedules,
        staff: getAllEmployees,
        create: createSchedule,
        update: updateSchedule,
        remove: deleteSchedule,
      }

  const [rows, setRows] = useState<Schedule[]>([])
  const [employees, setEmployees] = useState<AdminEmployeeRow[]>([])
  const [loading, setLoading] = useState(true)
  const [showForm, setShowForm] = useState(false)
  const [editingId, setEditingId] = useState<string | null>(null)
  const [form, setForm] = useState<FormState>(EMPTY)
  const [saving, setSaving] = useState(false)
  const [err, setErr] = useState<string | null>(null)
  const [ok, setOk] = useState<string | null>(null)
  // "Ərazi üzrə ayır" + "kim hansı növbədə": an area filter, and each shift row expands to its people.
  const [filterLoc, setFilterLoc] = useState<string | null>(null)
  const [expanded, setExpanded] = useState<string | null>(null)

  // The shift list's own request failed — «Növbə yoxdur» over it would invite making shifts that exist.
  const [listFailed, setListFailed] = useState<number | null>(null)
  async function refresh() {
    setLoading(true)
    // The two staff lists have different row types, so the type is named here; the rows are read by the cast below.
    const [s, e] = await Promise.all([asAnswer(api.list()), asAnswer<{ status: number; data: unknown }>(api.staff())])
    if (s.status === 200 && Array.isArray(s.data)) setRows(s.data as Schedule[])
    setListFailed(s.status === 200 ? null : s.status)
    if (e.status === 200 && Array.isArray(e.data)) setEmployees(e.data as AdminEmployeeRow[])
    setLoading(false)
  }

  useEffect(() => { void refresh() }, [])

  // The branch list for the form's picker. A manager gets their own branches back from the same
  // endpoint, so the choice they are offered is already the choice they are allowed.
  useEffect(() => {
    void asAnswer(getAdminLocations()).then(({ status, data }) => {
      if (status === 200 && Array.isArray(data)) setBranches(data.map((l) => ({ id: l.id, name: l.name })))
    })
  }, [])

  /** How many people are on each shift — the number that decides whether it can be deleted, and the
   *  one an admin needs before editing hours that will move somebody's pay. */
  const usedBy = (id: string) => employees.filter((e) => e.scheduleId === id && e.isActive).length
  // People on a shift within the chosen area (all areas when no filter) — for the shown count and the
  // expander. Delete still checks usedBy (the true total), so a filter can't green-light a delete.
  const staffOf = (id: string) =>
    employees.filter((e) => e.scheduleId === id && e.isActive && (!filterLoc || e.locationId === filterLoc))
  // Distinct areas that actually have staff, for the filter chips + per-shift grouping.
  const areas = Array.from(
    new Map(employees.filter((e) => e.isActive).map((e) => [e.locationId, e.locationName] as const)).entries(),
  )
    .map(([id, name]) => ({ id, name: name ?? '—' }))
    .sort((a, b) => a.name.localeCompare(b.name, 'az'))

  function startCreate() {
    setEditingId(null)
    setForm(EMPTY)
    setErr(null); setOk(null)
    setShowForm(true)
  }

  function startEdit(s: Schedule) {
    setEditingId(s.id)
    setForm({
      name: s.name,
      locationId: s.locationId ?? '',
      shiftStart: s.shiftStart,
      secondShiftStart: s.secondShiftStart ?? '',
      secondShiftEnd: s.secondShiftEnd ?? '',
      shiftEnd: s.shiftEnd,
      lateThresholdMinutes: String(s.lateThresholdMinutes),
      workDaysMask: s.workDaysMask,
      cycle: s.workCycleDays
        ? { days: s.workCycleDays, onDays: s.workCycleOnDays ?? 1, anchor: s.workCycleAnchor ?? '' }
        : NO_CYCLE,
      dayHours: { ...(s.dayHours ?? {}) },
      flexible: !!s.isFlexible,
      normKind: s.isFlexible && s.flexibleNormMinutes ? (s.flexibleNormPeriod === 'week' ? 'week' : 'day') : 'none',
      normHours: s.isFlexible && s.flexibleNormMinutes
        ? String(Math.round((s.flexibleNormMinutes / 60) * 100) / 100).replace('.', ',')
        : s.flexibleNormPeriod === 'week' ? '40' : '8',
    })
    setErr(null); setOk(null)
    setShowForm(true)
    // The form is at the top of the page: from a low row it would open off-screen.
    window.scrollTo({ top: 0, behavior: 'smooth' })
  }

  function toggleDay(bit: number) {
    setForm((f) => {
      const mask = f.workDaysMask ^ (1 << bit)
      // Turning a day OFF drops its hours with it: an override on a day nobody works is invisible in
      // the form and still in the column, waiting to surprise whoever turns the day back on.
      const dayHours = { ...f.dayHours }
      if ((mask & (1 << bit)) === 0) delete dayHours[String(bit)]
      return { ...f, workDaysMask: mask, dayHours }
    })
  }

  function setDayHours(key: string, hours: { start: string; end: string } | null) {
    setForm((f) => {
      const next = { ...f.dayHours }
      if (hours) next[key] = hours
      else delete next[key]
      return { ...f, dayHours: next }
    })
  }

  async function save() {
    if (!form.name.trim()) { setErr('Ad tələb olunur'); return }
    // A flexible shift's norm, in minutes — checked here so the admin sees the problem before the round trip.
    let normMinutes: number | null = null
    if (form.flexible && form.normKind !== 'none') {
      const hours = Number(form.normHours.replace(',', '.'))
      const max = form.normKind === 'week' ? 168 : 24
      if (!Number.isFinite(hours) || hours <= 0 || hours > max) {
        setErr(`Norma 0-dan böyük və ${max} saatdan az olmalıdır`)
        return
      }
      normMinutes = Math.round(hours * 60)
    }
    setSaving(true); setErr(null)
    if (form.flexible) {
      // No hours, no rotation, no second stretch and no per-day hours: the server stores the whole day. The mask is
      // kept only for a DAILY norm (the days it applies on).
      const flexiblePayload: ScheduleInput = {
        name: form.name.trim(),
        locationId: form.locationId || null,
        shiftStart: '00:00',
        shiftEnd: '23:59',
        secondShiftStart: null,
        secondShiftEnd: null,
        lateThresholdMinutes: Number(form.lateThresholdMinutes) || 0,
        workDaysMask: form.workDaysMask,
        workCycleDays: null,
        workCycleOnDays: null,
        workCycleAnchor: null,
        dayHours: {},
        isFlexible: true,
        flexibleNormMinutes: normMinutes,
        flexibleNormPeriod: form.normKind === 'week' ? 'week' : 'day',
      }
      const res = await asAnswer(editingId ? api.update(editingId, flexiblePayload) : api.create(flexiblePayload))
      afterSave(res)
      return
    }
    const payload: ScheduleInput = {
      name: form.name.trim(),
      locationId: form.locationId || null,
      shiftStart: form.shiftStart,
      // Sent as a pair or not at all — the server treats a half-filled window as absent, so an
      // abandoned second row produces an ordinary shift rather than a broken split one.
      secondShiftStart: form.secondShiftStart || null,
      secondShiftEnd: form.secondShiftEnd || null,
      shiftEnd: form.shiftEnd,
      lateThresholdMinutes: Number(form.lateThresholdMinutes) || 0,
      workDaysMask: form.workDaysMask,
      workCycleDays: form.cycle.days,
      workCycleOnDays: form.cycle.days ? form.cycle.onDays : null,
      workCycleAnchor: form.cycle.days ? form.cycle.anchor || null : null,
      // A rotation replaces the weekly calendar, so "this weekday is different" has nothing to attach
      // to — the form hides the section then, and this makes sure a leftover cannot be saved either.
      dayHours: form.cycle.days ? {} : form.dayHours,
      // Said outright, so turning «Elastik» off on an existing shift really turns it off.
      isFlexible: false,
    }
    const res = await asAnswer(editingId ? api.update(editingId, payload) : api.create(payload))
    afterSave(res)
  }

  function afterSave(res: { status: number; data?: unknown }) {
    const data = res.data as { error?: string } | undefined
    setSaving(false)
    if (res.status === 200 && data && !('error' in data)) {
      setOk(editingId ? 'Növbə yeniləndi' : 'Növbə yaradıldı')
      setShowForm(false)
      void refresh()
    } else {
      const code = data && 'error' in data ? data.error ?? '' : ''
      setErr(ERRORS[code] ?? 'Yadda saxlanmadı')
    }
  }

  async function remove(s: Schedule) {
    const n = usedBy(s.id)
    if (n > 0) {
      window.alert(`"${s.name}" növbəsində ${n} işçi var. Əvvəlcə onları başqa növbəyə keçirin.`)
      return
    }
    if (!window.confirm(`"${s.name}" növbəsi silinsin?`)) return
    const { status, data } = await asAnswer(api.remove(s.id))
    if (status === 200) { setOk('Növbə silindi'); void refresh() }
    else if (data && 'error' in data && data.error === 'ScheduleInUse')
      setErr('Bu növbədə işçi var — silmək olmaz')
    else if (data && 'error' in data && data.error === 'ScheduleInPlan')
      setErr('Bu növbə qarşıdakı günlərin planında var — əvvəlcə planı dəyişin')
    else setErr('Silinmədi')
  }

  /** Human summary of which days a shift covers — a bitmask is not something to read off a screen. */
  function daysLabel(s: Schedule): string {
    if (s.workCycleDays) {
      const off = s.workCycleDays - (s.workCycleOnDays ?? 1)
      if (s.workCycleDays === 2) return '🔄 Bir gündən bir'
      if (s.workCycleDays === 3 && s.workCycleOnDays === 1) return '🔄 Sutka (1/2)'
      return `🔄 ${s.workCycleOnDays} iş / ${off} istirahət`
    }
    const on = BIT.map((b, i) => ((s.workDaysMask & (1 << b)) !== 0 ? DAYS[i] : null)).filter(Boolean)
    if (on.length === 7) return 'Hər gün'
    if (on.length === 6 && (s.workDaysMask & 1) === 0) return 'B.e – Ş (bazar istirahət)'
    return on.join(', ')
  }

  return (
    <div>
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 16, gap: 12, flexWrap: 'wrap' }}>
        <p className="muted" style={{ fontSize: 13, margin: 0, maxWidth: '62ch', lineHeight: 1.6 }}>
          Növbəni bir dəfə qurursunuz, sonra işçiləri ona təyin edir və ya «Plan»da günlərə yazırsınız. Saatları
          dəyişsəniz, yeni saatlar <b>bu gündən</b> qüvvəyə minir — keçmiş günlərin hesabatı köhnə saatlarla qalır.
          {isManager && ' Başqa filialın işçisi olan növbəni dəyişə bilməzsiniz.'}
        </p>
        {mayManage && <button className="btn btn-primary" onClick={startCreate}>+ Yeni növbə</button>}
      </div>

      {/* Ərazi üzrə ayır: filter the per-shift counts and the expander to one branch. */}
      {areas.length > 1 && (
        <div className="chip-row" style={{ marginBottom: 14 }}>
          <button type="button" className={`chip${!filterLoc ? ' active' : ''}`} aria-pressed={!filterLoc} onClick={() => setFilterLoc(null)}>
            Bütün filiallar
          </button>
          {areas.map((a) => (
            <button key={a.id} type="button" className={`chip${filterLoc === a.id ? ' active' : ''}`} aria-pressed={filterLoc === a.id} onClick={() => setFilterLoc(a.id)}>
              {a.name}
            </button>
          ))}
        </div>
      )}

      {ok && <div className="fb fb-ok" style={{ marginBottom: 12 }}><IconCheck /><span>{ok}</span></div>}
      {err && !showForm && <div className="fb fb-err" style={{ marginBottom: 12 }}><IconX /><span>{err}</span></div>}

      {showForm && (
        <div className="card card-pad" style={{ marginBottom: 16 }}>
          <div className="card-title">{editingId ? 'Növbəni redaktə et' : 'Yeni növbə'}</div>

          <div className="form-row cols2">
            <div>
              <label className="form-label">Ad</label>
              <input
                className="inp"
                placeholder="məs. Gecə A"
                value={form.name}
                onChange={(e) => setForm((f) => ({ ...f, name: e.target.value }))}
              />
            </div>
            <div>
              {/* Which branch this shift belongs to. Left on "Bütün şirkət" it behaves exactly as
                  every shift did before there was a choice — offered to everybody. Pinned to a branch
                  it appears only on that branch's staff cards, which is the difference between a
                  picker of two and a picker of twenty once there are ten branches. */}
              <label className="form-label">Filial</label>
              <select
                className="inp"
                value={form.locationId}
                onChange={(e) => setForm((f) => ({ ...f, locationId: e.target.value }))}
              >
                <option value="">Bütün şirkət</option>
                {branches.map((b) => (
                  <option key={b.id} value={b.id}>{b.name}</option>
                ))}
              </select>
            </div>
            {!form.flexible && (
            <div>
              <label className="form-label">Gecikmə həddi (dəq)</label>
              <input
                className="inp"
                type="number"
                min={0}
                value={form.lateThresholdMinutes}
                onChange={(e) => setForm((f) => ({ ...f, lateThresholdMinutes: e.target.value }))}
              />
            </div>
            )}
          </div>

          {/* İş rejimi. «Sabit saatlar» is every shift there has ever been; «Elastik» has no hours at all, so
              everything below that describes hours is hidden rather than left to be filled in for nothing. */}
          <div style={{ marginBottom: 14 }}>
            <label className="form-label">İş rejimi</label>
            <div className="seg" role="group" aria-label="İş rejimi" style={{ maxWidth: 360 }}>
              <button type="button" className="seg-btn" aria-pressed={!form.flexible}
                onClick={() => setForm((f) => ({ ...f, flexible: false }))}>Sabit saatlar</button>
              <button type="button" className="seg-btn" aria-pressed={form.flexible}
                onClick={() => setForm((f) => ({ ...f, flexible: true }))}>Sərbəst</button>
            </div>
          </div>

          {form.flexible && (
            <FlexibleFields
              form={form}
              setForm={setForm}
              onToggleDay={toggleDay}
              editing={editingId != null}
            />
          )}

          {!form.flexible && (<>
          <div className="form-row cols2">
            <div>
              <label className="form-label">Başlama</label>
              <input className="inp" type="time" value={form.shiftStart}
                onChange={(e) => setForm((f) => ({ ...f, shiftStart: e.target.value }))} />
            </div>
            <div>
              <label className="form-label">Bitmə</label>
              <input className="inp" type="time" value={form.shiftEnd}
                onChange={(e) => setForm((f) => ({ ...f, shiftEnd: e.target.value }))} />
            </div>
          </div>
          {form.shiftEnd < form.shiftStart && (
            <div className="fb fb-info" style={{ marginBottom: 14 }}>
              <span>🌙 Gecə növbəsi — gecə yarısını keçir, səhər çıxış həmin növbəyə yazılır.</span>
            </div>
          )}

          {/* The second stretch of a double day. Left empty by every ordinary shift, and that is what
              keeps the second-block scan path out of reach for everybody who works one stretch. */}
          <div className="form-row cols2" style={{ marginBottom: 6 }}>
            <div>
              <label className="form-label">İkinci blok — başlama <span className="muted">(istəyə bağlı)</span></label>
              <input className="inp" type="time" value={form.secondShiftStart}
                onChange={(e) => setForm((f) => ({ ...f, secondShiftStart: e.target.value }))} />
            </div>
            <div>
              <label className="form-label">İkinci blok — bitmə</label>
              <input className="inp" type="time" value={form.secondShiftEnd}
                disabled={!form.secondShiftStart}
                onChange={(e) => setForm((f) => ({ ...f, secondShiftEnd: e.target.value }))} />
            </div>
          </div>
          <div className="muted" style={{ fontSize: 12, marginBottom: 14, lineHeight: 1.6 }}>
            Günü <b>iki hissəyə bölünən</b> briqadalar üçün — məs. 07:00–11:00, sonra evə, axşam
            22:00-dan səhər 07:00-a qədər. Boş buraxsanız növbə adi qaydada bir hissədən ibarət olur.
            {form.secondShiftStart && form.secondShiftEnd && (
              <> <b style={{ color: 'var(--c900)' }}>
                İkiqat gün: {form.shiftStart}–{form.shiftEnd} və {form.secondShiftStart}–{form.secondShiftEnd}.
              </b></>
            )}
          </div>

          {/* The rotation replaces the weekly days entirely, so only one of the two is ever shown. */}
          {!form.cycle.days && (
            <div style={{ marginBottom: 14 }}>
              <label className="form-label">İş günləri</label>
              <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
                {DAYS.map((d, i) => {
                  const on = (form.workDaysMask & (1 << BIT[i])) !== 0
                  return (
                    <button key={d} type="button" className={on ? 'chip active' : 'chip'} onClick={() => toggleDay(BIT[i])}>
                      {d}
                    </button>
                  )
                })}
              </div>
            </div>
          )}

          {/* Days that run to a different clock.
              A shift held one start and one end, which cannot describe a crew that works 08:00–18:00
              on weekdays and 09:00–18:00 at the weekend — and an employee holds one schedule, so
              there was nowhere to put the second pair. Only the days that DIFFER are listed; every
              other working day follows the times above.
              Hidden under a rotation, which replaces the weekly calendar rather than layering on it. */}
          {!form.cycle.days && (
            <div style={{ marginBottom: 14 }}>
              <label className="form-label">Fərqli saatlı günlər</label>
              {Object.keys(form.dayHours).length === 0 && (
                <div className="muted" style={{ fontSize: 12, marginBottom: 8 }}>
                  Hamısı yuxarıdakı saatla işləyir. Bir günün saatı fərqlidirsə, onu aşağıdan əlavə edin.
                </div>
              )}
              {DAYS.map((label, i) => {
                const key = String(BIT[i])
                const hours = form.dayHours[key]
                if (!hours) return null
                return (
                  <div key={key} style={{ display: 'flex', gap: 8, alignItems: 'center', marginBottom: 6, flexWrap: 'wrap' }}>
                    <span className="chip active" style={{ cursor: 'default', minWidth: 46, textAlign: 'center' }}>{label}</span>
                    <input
                      className="inp" type="time" style={{ width: 120 }} value={hours.start}
                      onChange={(e) => setDayHours(key, { ...hours, start: e.target.value })}
                    />
                    <span className="muted">–</span>
                    <input
                      className="inp" type="time" style={{ width: 120 }} value={hours.end}
                      onChange={(e) => setDayHours(key, { ...hours, end: e.target.value })}
                    />
                    <button type="button" className="btn btn-sm" onClick={() => setDayHours(key, null)}>Sil</button>
                  </div>
                )
              })}
              {/* Only offers days the shift actually works — an override on a day off means nothing. */}
              <select
                className="inp"
                style={{ width: 'auto', minWidth: 190, padding: '6px 10px', fontSize: 12, marginTop: 4 }}
                value=""
                onChange={(e) => {
                  if (!e.target.value) return
                  setDayHours(e.target.value, { start: form.shiftStart, end: form.shiftEnd })
                }}
              >
                <option value="">+ Fərqli saatlı gün əlavə et</option>
                {DAYS.map((label, i) => {
                  const key = String(BIT[i])
                  const works = (form.workDaysMask & (1 << BIT[i])) !== 0
                  if (!works || form.dayHours[key]) return null
                  return <option key={key} value={key}>{label}</option>
                })}
              </select>
            </div>
          )}

          {/* The key: the picker remembers that «Fərdi…» was chosen, and that belongs to one shift, not to the next. */}
          <WorkCyclePicker key={editingId ?? 'new'} value={form.cycle} onChange={(cycle) => setForm((f) => ({ ...f, cycle }))} />
          </>)}

          {err && <div className="fb fb-err" style={{ marginTop: 10 }}><IconX /><span>{err}</span></div>}

          <div style={{ display: 'flex', gap: 8, marginTop: 14 }}>
            <button className="btn btn-primary" disabled={saving} onClick={() => void save()}>
              <IconCheck />{saving ? 'Yadda saxlanır…' : 'Yadda saxla'}
            </button>
            <button className="btn" onClick={() => setShowForm(false)}>Ləğv et</button>
          </div>
        </div>
      )}

      {loading && <div className="card panel-wait">Yüklənir…</div>}
      {!loading && listFailed != null && (
        <div className="card panel-empty">{listFailureText(listFailed)}</div>
      )}
      {!loading && listFailed == null && rows.length === 0 && (
        <div className="card panel-empty">
          Növbə yoxdur. «Yeni növbə» ilə başlayın.
        </div>
      )}

      {!loading && rows.length > 0 && (
        <div className="tbl-wrap tbl-cards">
          <table>
            <thead>
              <tr>
                <th>Ad</th><th>Saatlar</th><th>Günlər</th><th>İşçi</th><th></th>
              </tr>
            </thead>
            <tbody>
              {rows.map((s) => {
                const people = staffOf(s.id)
                const isOpen = expanded === s.id
                // Group this shift's people by their branch — the "ərazi üzrə" cut of who is on it.
                const byArea = new Map<string, typeof people>()
                for (const e of people) {
                  const key = e.locationName ?? '—'
                  const arr = byArea.get(key)
                  if (arr) arr.push(e)
                  else byArea.set(key, [e])
                }
                const areaGroups = Array.from(byArea.entries()).sort((a, b) => a[0].localeCompare(b[0], 'az'))
                return (
                  <Fragment key={s.id}>
                    <tr onClick={() => setExpanded(isOpen ? null : s.id)} style={{ cursor: 'pointer' }}>
                      <td data-label="Ad">
                        <b>{s.name}</b>
                        <div style={{ fontSize: 11, color: 'var(--c400)', marginTop: 2 }}>
                          {s.locationName ?? 'bütün şirkət'}
                        </div>
                      </td>
                      <td data-label="Saatlar">
                        {s.isFlexible ? (
                          <>
                            <span className="pill pill-info">Sərbəst</span>
                            <div style={{ fontSize: 11, color: 'var(--c400)', marginTop: 4 }}>{normLabel(s)}</div>
                          </>
                        ) : (<>
                        {s.shiftStart}–{s.shiftEnd}{s.isOvernight ? ' 🌙' : ''}
                        {/* A split day's second stretch. Shown on its own line rather than appended:
                            the two are hours apart with the crew at home in between, and «07:00–11:00
                            + 22:00–07:00» read as one run of sixteen hours to everybody who saw it. */}
                        {s.isSplit && (
                          <div style={{ fontSize: 11, color: 'var(--c400)', marginTop: 2 }}>
                            + {s.secondShiftStart}–{s.secondShiftEnd} 🌙
                          </div>
                        )}
                        </>)}
                      </td>
                      <td data-label="Günlər">
                        {s.isFlexible
                          ? s.flexibleNormMinutes && s.flexibleNormPeriod !== 'week' ? `Norma: ${daysLabel(s)}` : 'İstənilən gün'
                          : daysLabel(s)}
                      </td>
                      <td data-label="İşçi">
                        <span style={{ fontWeight: 700 }}>{people.length}</span>
                        {people.length > 0 && (
                          <span style={{ marginLeft: 6, color: 'var(--c500)', fontSize: 12 }}>{isOpen ? '▲' : '▼'}</span>
                        )}
                      </td>
                      <td>
                        <div style={{ display: 'flex', gap: 6, justifyContent: 'flex-end' }} onClick={(e) => e.stopPropagation()}>
                          {mayManage && <>
                            <button className="btn btn-sm" onClick={() => startEdit(s)}>Redaktə</button>
                            <button className="btn btn-sm btn-danger" onClick={() => void remove(s)}><IconTrash /></button>
                          </>}
                        </div>
                      </td>
                    </tr>
                    {isOpen && (
                      <tr>
                        <td colSpan={5} style={{ background: 'var(--c50)' }}>
                          {people.length === 0 ? (
                            <span className="muted" style={{ fontSize: 13 }}>
                              Bu növbədə {filterLoc ? 'bu filialda ' : ''}işçi yoxdur.
                            </span>
                          ) : (
                            <div style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
                              {areaGroups.map(([loc, list]) => (
                                <div key={loc}>
                                  <div style={{ fontSize: 12, fontWeight: 700, color: 'var(--c500)', marginBottom: 6 }}>
                                    📍 {loc} · {list.length}
                                  </div>
                                  <div style={{ display: 'flex', flexWrap: 'wrap', gap: 8 }}>
                                    {list.map((e) => (
                                      <span key={e.id} style={{ display: 'inline-block', padding: '4px 10px', borderRadius: 999, background: 'var(--white)', border: '1px solid var(--c200)', fontSize: 13 }}>
                                        <EmployeeLink id={e.id} name={e.fullName} />
                                      </span>
                                    ))}
                                  </div>
                                </div>
                              ))}
                            </div>
                          )}
                        </td>
                      </tr>
                    )}
                  </Fragment>
                )
              })}
            </tbody>
          </table>
        </div>
      )}
    </div>
  )
}

/**
 * The «Elastik» half of the shift form: what the mode means, in one sentence the admin can repeat to staff, and the
 * optional hour norm. Kept apart so the fixed-hours form above stays exactly as it was.
 */
function FlexibleFields({ form, setForm, onToggleDay, editing }: {
  form: FormState
  setForm: (update: (f: FormState) => FormState) => void
  onToggleDay: (bit: number) => void
  editing: boolean
}) {
  const kinds: { key: NormKind; label: string }[] = [
    { key: 'none', label: 'Normasız' },
    { key: 'day', label: 'Gündəlik' },
    { key: 'week', label: 'Həftəlik' },
  ]
  return (
    <div style={{ marginBottom: 14 }}>
      <div className="fb fb-info" style={{ marginBottom: 14 }}>
        <span>
          İşçi <b>istənilən saatda</b> gəlib-gedir, gündə bir neçə dəfə də ola bilər. Gecikmə, tez çıxma və qayıb
          hesablanmır — yalnız <b>faktiki işlənmiş saatlar</b>. Gəlmədiyi gün 0 saatdır; gecə yarısını keçən iş
          başladığı günə yazılır.
          {editing && <> Dəyişiklik <b>bu gündən</b> qüvvəyə minir — keçmiş günlər əvvəlki qaydada qalır.</>}
        </span>
      </div>

      <label className="form-label">Saat norması <span className="muted">(istəyə bağlı — yalnız müqayisə üçün)</span></label>
      <div className="seg" role="group" aria-label="Saat norması" style={{ maxWidth: 360, marginBottom: 10 }}>
        {kinds.map((k) => (
          <button key={k.key} type="button" className="seg-btn" aria-pressed={form.normKind === k.key}
            onClick={() => setForm((f) => ({
              ...f,
              normKind: k.key,
              // A sensible starting figure when switching between day and week.
              normHours: k.key === 'week' && f.normKind !== 'week' ? '40' : k.key === 'day' && f.normKind !== 'day' ? '8' : f.normHours,
            }))}>{k.label}</button>
        ))}
      </div>

      {form.normKind !== 'none' && (
        <div style={{ display: 'flex', gap: 8, alignItems: 'center', marginBottom: 10, flexWrap: 'wrap' }}>
          <input
            className="inp"
            inputMode="decimal"
            style={{ width: 110 }}
            aria-label="Norma, saat"
            value={form.normHours}
            onChange={(e) => setForm((f) => ({ ...f, normHours: e.target.value }))}
          />
          <span className="muted">saat / {form.normKind === 'week' ? 'həftə' : 'gün'}</span>
        </div>
      )}

      {form.normKind === 'day' && (
        <div style={{ marginBottom: 6 }}>
          <label className="form-label">Norma hansı günlərə aiddir</label>
          <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
            {DAYS.map((d, i) => {
              const on = (form.workDaysMask & (1 << BIT[i])) !== 0
              return (
                <button key={d} type="button" className={on ? 'chip active' : 'chip'} onClick={() => onToggleDay(BIT[i])}>
                  {d}
                </button>
              )
            })}
          </div>
        </div>
      )}

      <div className="muted" style={{ fontSize: 12, lineHeight: 1.6 }}>
        {form.normKind === 'none'
          ? 'Hesabatda yalnız işlənmiş saatlar göstərilir.'
          : 'Hesabat və tabeldə «Norma» ilə müqayisə göstərilir. Normanın tamamlanmaması gecikmə və ya qayıb sayılmır.'}
      </div>
    </div>
  )
}

/**
 * «Növbələr»: the plan first — who works which shift on which day — and the shift templates behind it second. The
 * templates are set up once; the plan is the daily work, so it is what the page opens on.
 */
export function SchedulesPage() {
  const [params, setParams] = useSearchParams()
  const tab = params.get('tab') === 'sablonlar' ? 'templates' : 'plan'
  const show = (next: 'plan' | 'templates') => setParams(next === 'plan' ? {} : { tab: 'sablonlar' }, { replace: true })
  return (
    <div>
      <div className="seg" role="group" aria-label="Növbələr" style={{ maxWidth: 360, marginBottom: 16 }}>
        <button type="button" className="seg-btn" aria-pressed={tab === 'plan'} onClick={() => show('plan')}>Plan</button>
        <button type="button" className="seg-btn" aria-pressed={tab === 'templates'} onClick={() => show('templates')}>Növbə şablonları</button>
      </div>
      {tab === 'plan' ? <ShiftPlanner /> : <ShiftTemplates />}
    </div>
  )
}
