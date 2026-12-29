import { useEffect, useState } from 'react'
import { Link, useNavigate, useParams } from 'react-router-dom'
import {
  getEmployee,
  getSummary,
  getEmployeeDays,
  getDeviceBindings,
  revokeDeviceBinding,
  resetPin,
  reinviteEmployee,
  updateEmployee,
  type AdminEmployee,
  type EmployeeReportRow,
  type EmployeeDay,
  type DeviceBinding,
  type InviteResult,
} from '../../api/admin'
import { getEmployeeAttendance, getCheckOutPhotoUrl, getPhotoUrl, adminUpdateRecord, adminCreateRecord, adminClearCheckout, adminDeleteRecord } from '../../api/attendance'
import type { AttendanceRecord, PhotoUrlResponse } from '../../api/attendance'
import { PhotoCompareModal } from '../../components/PhotoCompareModal'
import { ExitCheckTag } from '../../components/ExitCheckTag'
import { exitCheckView } from '../../lib/exitSelfie'
import { COMPANY_FEATURE, useCompanyFeature } from '../../lib/companyFeatures'
import { ShiftOverridesCard } from './ShiftOverridesCard'
import { EmploymentDatesCard } from './EmploymentDatesCard'
import { HrProfileCard } from './HrProfileCard'
import { PresenceChecksCard } from './PresenceChecksCard'
import { RecordBadge, leaveVisual } from '../../components/StatusBadge'
import { companyDate, companyMonthStart, initials } from '../../lib/att'
import { fmtDate, fmtDuration, fmtPhone, fmtTime, fromCompanyInputValue, toCompanyInputValue } from '../../lib/format'
import { manualRecordTimes } from '../../lib/manualRecord'
import { deactivatedLine } from '../../lib/activation'
import { IconCamera, IconCheck, IconLaptop, IconPhone, IconX } from '../../components/icons'
import { useAuth } from '../../auth/AuthContext'
import { useAccess, useHolds, useScopedRole } from '../../auth/AccessContext'
import { listFailureText } from '../../lib/listFailure'
import { AWAITING_APPROVAL, CORRECTION_ERROR, UNDO_ERROR, correctionError, useCorrectionReason } from '../../components/CorrectionReason'
import { PersonAccessCard } from '../../components/PersonAccessCard'
import {
  activeRefusalText, getManagerEmployee, resetManagerEmployeePin, updateManagerEmployee, withActive,
  type ManagerEmployee,
} from '../../api/manager'
import { getEquipmentByEmployee, type EquipmentRecord } from '../../api/equipment'
import { useRoleLabels } from '../../lib/useRoleLabels'

/**
 * What the server refused, said plainly. Every one of these used to arrive as «Qeyd yaradılmadı»,
 * which tells the person neither what is wrong nor what to change — and the commonest of them,
 * a night whose check-out looked earlier than its check-in, was not their mistake at all.
 */
const CREATE_ERROR: Record<string, string> = {
  RecordAlreadyExists: 'Bu gün üçün artıq qeyd var — sətri redaktə edin',
  CheckOutBeforeCheckIn: 'Çıxış girişdən əvvəl ola bilməz',
  CheckInInFuture: 'Giriş vaxtı gələcəkdə ola bilməz',
  CheckOutInFuture: 'Çıxış vaxtı hələ gəlməyib',
  DateInFuture: 'Gələcək tarixə qeyd yazmaq olmaz',
  Forbidden: 'Bu işçi sizin idarənizdə deyil',
  EmployeeNotFound: 'İşçi tapılmadı',
  LocationNotFound: 'İşçinin filialı təyin olunmayıb',
  // The edit, clear-checkout and delete answers — same screen, same need to say why.
  OutOfScope: 'Bu qeydi dəyişə bilməzsiniz — menecer yalnız öz ərazisindəki adi işçilərin qeydini düzəldir',
  NothingToUpdate: 'Heç nə dəyişmədi',
  RecordNotFound: 'Qeyd tapılmadı — səhifəni yeniləyin',
  // Since 2026-10-15: every correction says why, and nobody corrects their own day.
  ...CORRECTION_ERROR,
}


/** One employee's full profile: identity + this-month summary + recent attendance + photos + devices,
 * with the key actions (edit, PIN reset, activate/deactivate, invite link) in one place. All data comes
 * from existing admin endpoints — no new backend. Reached at /admin/employees/:id. */
export function EmployeeProfilePage() {
  // The name the role is shown under (lib/roleNames) — display only.
  const roleLabels = useRoleLabels()
  const { ask: askReason, dialog: reasonDialog } = useCorrectionReason()
  // Role decides which API this screen talks to, never what it hides. A manager's data comes from
  // /api/manager/*, which cannot carry salary or role at all.
  const { employeeId: myId } = useAuth()
  const { access } = useAccess()
  // The card's shape by «employees.view» (useScopedRole). What it offers on top asks for its own right in
  // Enforced: correcting a day «attendance.correct», a selfie «attendance.photos.view», a roster day
  // «schedules.assign» — a timekeeper edits a profile but does not rewrite a paid day.
  const role = useScopedRole('employees.view')
  const isManager = role === 'Manager'
  const mayCorrect = useHolds('attendance.correct', true)
  const mayViewPhotos = useHolds('attendance.photos.view', true)
  const mayRoster = useHolds('schedules.assign', true)
  // Presence checks ride on the anti-fraud right, like voiding a faked day; the server narrows it to the caller's area.
  const mayCheckPresence = useHolds('attendance.fraud', true)
  // The hire and leaving dates are written by the admin endpoint, which asks for «employees.update» company-wide —
  // they move the payroll, so they are not a branch-level edit.
  const mayEditEmployment = !isManager
    && (access?.mode !== 'Enforced' || access.permissions.some((p) => p.key === 'employees.update' && p.company))
  // The HR card (HR Faza 1A) is the Company administrator's alone, where the company has the HR module: the server
  // keeps its endpoints to that role in every mode, so in Enforced the card is offered to them only — a timekeeper
  // with the Admin role in the token would be shown a card that refuses.
  const hrOn = useCompanyFeature(COMPANY_FEATURE.HrLeave)
  const mayViewHr = !isManager && hrOn && (access?.mode !== 'Enforced' || !!access?.companyAdmin)
  /**
   * Whether this caller may ACT on the person whose card is open.
   *
   * Opening a card and changing it are two different boundaries. A manager may open anyone at their
   * branches — a peer, the admin who clocks in there — because a name on a board should never be dead
   * text. They may change only their own plain staff. Without this the card offered PIN reset and
   * deactivate on an admin, and the refusal arrived as a 403 the person reads as a broken button.
   */
  const [manageable, setManageable] = useState(true)
  // A fellow manager's card, opened by a manager: editable since 2026-09-18, but switching them off
  // stays with the admin (the server refuses it), so the button is not offered.
  const [colleague, setColleague] = useState(false)
  /** The PIN reset reaches further than the edit for a manager — a fellow manager, or staff at another
   *  area (see CredentialTargetAsync) — so it has its own answer instead of riding on `manageable`. */
  const [canResetPin, setCanResetPin] = useState(true)
  // Switching someone off is a right of its own («employees.deactivate»): a Tabelçi edits the card but
  // does not hold it, and the server refuses the toggle for them.
  const [canDeactivate, setCanDeactivate] = useState(true)
  const { id } = useParams<{ id: string }>()
  const navigate = useNavigate()

  const [emp, setEmp] = useState<AdminEmployee | null>(null)
  const [records, setRecords] = useState<AttendanceRecord[]>([])
  const [summary, setSummary] = useState<EmployeeReportRow | null>(null)
  // Day-by-day rows behind the "Bu ay" tiles, and which tile is currently expanded.
  const [monthDays, setMonthDays] = useState<EmployeeDay[]>([])
  const [openMetric, setOpenMetric] = useState<string | null>(null)
  const [devices, setDevices] = useState<DeviceBinding[]>([])
  /** Which of the card's lists did not come (their status) — so «yoxdur» is said only when it is true. */
  const [failed, setFailed] = useState<{ attendance?: number; devices?: number; summary?: number }>({})
  const [equipment, setEquipment] = useState<EquipmentRecord[]>([])
  const [loading, setLoading] = useState(true)
  const [notFound, setNotFound] = useState(false)
  const [busy, setBusy] = useState(false)
  const [err, setErr] = useState<string | null>(null)
  const [pin, setPin] = useState<string | null>(null)
  const [invite, setInvite] = useState<InviteResult | null>(null)
  // Attendance correction, in place — so a wrong day is fixed from the profile, not by hopping back
  // to the employees list. Same admin endpoints the list used.
  // Per-record selfie viewer — "Şəklə bax" on a row opens that day's check-in photo (vs the
  // reference) in the same modal the today board and photo audit use.
  const [photoModal, setPhotoModal] = useState<{ title: string; photo: PhotoUrlResponse; caption?: string } | null>(null)
  const [photoBusyId, setPhotoBusyId] = useState<string | null>(null)
  // «Çıxış selfisi»: whether the company has the exit face check on now — its exit photographs open only then.
  const exitModuleOn = useCompanyFeature(COMPANY_FEATURE.ExitFaceCheck)
  const [editRecId, setEditRecId] = useState<string | null>(null)
  /** A correction to one's own day sent for a second approval — said, not shown as an error. */
  const [recNote, setRecNote] = useState<string | null>(null)
  const [editIn, setEditIn] = useState('')
  const [editOut, setEditOut] = useState('')
  const [showCreate, setShowCreate] = useState(false)
  const [crDate, setCrDate] = useState('')
  const [crIn, setCrIn] = useState('')
  const [crOut, setCrOut] = useState('')
  const [recBusy, setRecBusy] = useState(false)
  const [recErr, setRecErr] = useState<string | null>(null)

  useEffect(() => {
    void load()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [id])

  async function load() {
    if (!id) return
    setLoading(true)
    setErr(null)
    const now = new Date()
    // The company's month and date: the phone's own calendar, or UTC's, can still be the previous day — which on the
    // 1st put «from» in the wrong month, or «to» before «from».
    const monthStart = companyMonthStart(now)
    const today = companyDate(now)

    // A manager loads ONE person from their own endpoint. The admin roster is not merely bigger — it
    // is unscoped and carries monthlySalary, so it must never be the thing a manager's screen fetches
    // and filters client-side.
    const [empRes, attRes, devRes, sumRes, daysRes, equipRes] = await Promise.all([
      isManager ? getManagerEmployee(id) : getEmployee(id),
      getEmployeeAttendance(id),
      getDeviceBindings(),
      getSummary(monthStart, today),
      getEmployeeDays(id, monthStart, today),
      // The equipment register is an Admin screen and its endpoint is [Authorize(Roles = "Admin")],
      // so asking as a manager would be a 403 on every profile they open — for a section whose only
      // control links to a page they cannot reach.
      isManager ? Promise.resolve(null) : getEquipmentByEmployee(id),
    ])
    if (daysRes.status === 200 && Array.isArray(daysRes.data)) setMonthDays(daysRes.data)

    const found = empRes.status !== 200 || !empRes.data || 'error' in empRes.data
      ? null
      : Array.isArray(empRes.data)
        ? empRes.data.find((e) => e.id === id) ?? null
        // BOTH sides now answer with one employee, so this is the branch that runs. The admin screen
        // used to ask for the entire roster and pick a row out of it in the browser — nine hundred
        // people loaded to show one, on every profile opened.
        //
        // The manager row is the same shape minus salary and role, so the cast goes through unknown
        // rather than pretending the two types overlap. The fields this screen reads (identity,
        // hours, shift, flags) are present on both; salary it never displays, and role only
        // decorates a badge.
        : (empRes.data as unknown as AdminEmployee)
    setEmp(found)
    // The manager endpoint says so outright; an admin may act on anyone.
    const flags = found as unknown as {
      manageable?: boolean
      credentialsManageable?: boolean
      isColleague?: boolean
      deactivatable?: boolean
    } | null
    setManageable(!isManager || flags?.manageable === true)
    setColleague(isManager && flags?.isColleague === true)
    setCanResetPin(!isManager || flags?.manageable === true || flags?.credentialsManageable === true)
    setCanDeactivate(!isManager || flags?.deactivatable === true)
    if (!found) {
      setNotFound(true)
      setLoading(false)
      return
    }
    const recs = attRes.status === 200 && Array.isArray(attRes.data) ? attRes.data : []
    setRecords(recs)
    setFailed({
      attendance: attRes.status === 200 ? undefined : attRes.status,
      devices: devRes.status === 200 ? undefined : devRes.status,
      summary: sumRes.status === 200 ? undefined : sumRes.status,
    })
    if (devRes.status === 200 && Array.isArray(devRes.data)) setDevices(devRes.data.filter((d) => d.employeeId === id))
    if (equipRes?.status === 200 && Array.isArray(equipRes.data)) setEquipment(equipRes.data)
    if (sumRes.status === 200 && sumRes.data && 'rows' in sumRes.data)
      setSummary(sumRes.data.rows.find((r) => r.employeeId === id) ?? null)

    // No photo prefetch: nothing on this page shows a selfie until someone asks for a specific
    // flagged day, so the presigned URL is fetched then (viewRecordPhoto), not on every open.
    setLoading(false)
  }

  async function onResetPin() {
    if (!emp) return
    // A manager may now reset a fellow manager's PIN, and the PIN that comes back opens that account —
    // one deliberate confirmation, saying what is at stake, before it happens.
    if (isManager && !window.confirm(`${emp.fullName} üçün yeni müvəqqəti PIN yaradılsın?\n\nKöhnə PIN dərhal işləməyəcək. Bu əməliyyat jurnala sizin adınızla yazılır.`)) return
    setBusy(true)
    setErr(null)
    // The manager twin re-checks the branch and the target's role; the admin one 403s for them
    // outright, so an unbranched call made the button look broken rather than refused.
    const r = isManager ? await resetManagerEmployeePin(emp.id) : await resetPin(emp.id)
    setBusy(false)
    if (r.status === 200 && r.data && 'tempPin' in r.data) setPin(r.data.tempPin)
    else setErr('PIN sıfırlanmadı')
  }

  async function onReinvite() {
    if (!emp) return
    setBusy(true)
    setErr(null)
    const r = await reinviteEmployee(emp.id)
    setBusy(false)
    if (r.status === 200 && r.data && 'activationUrl' in r.data) setInvite(r.data)
    else setErr('Link yaradılmadı')
  }

  async function onToggleActive() {
    if (!emp) return
    if (!window.confirm(emp.isActive ? `"${emp.fullName}" deaktiv edilsin? Girişi bağlanacaq.` : `"${emp.fullName}" yenidən aktiv edilsin?`))
      return
    setBusy(true)
    setErr(null)
    // THE hazard on this screen. EmployeeUpdateRequest null-defaults every field, so this re-sends
    // the whole employee to change one flag — including monthlySalary. A manager's `emp` never
    // carries salary (their endpoint does not send it), so routing their save to the admin PUT would
    // wipe the salary of every person they toggled, silently, one at a time. The manager endpoint
    // has no salary field at all, which is why the branch is here and not a hidden input.
    // A manager's `emp` IS their single card (see load), so withActive re-sends every field it carries —
    // omitted means cleared, and nothing about the person may vanish because they were deactivated.
    const r = isManager
      ? await updateManagerEmployee(emp.id, withActive(emp as unknown as ManagerEmployee, !emp.isActive))
      : await updateEmployee(emp.id, {
      fullName: emp.fullName,
      // Re-sent like the rest — an omitted part would blank it and the backend would recompose the
      // name from the remaining fields.
      firstName: emp.firstName,
      lastName: emp.lastName,
      email: emp.email || null,
      phoneNumber: emp.phoneNumber,
      locationId: emp.locationId,
      role: emp.role,
      fatherName: emp.fatherName,
      position: emp.position,
      birthYear: emp.birthYear,
      // Re-send these too, or this partial update would blank them (the request defaults them to null).
      birthDate: emp.birthDate ?? null,
      monthlySalary: emp.monthlySalary ?? null,
      photoExempt: emp.photoExempt === true,
      canFieldCheckIn: emp.canFieldCheckIn === true,
      canShareDevice: emp.canShareDevice === true,
      qrlessCheckInOverride: emp.qrlessCheckInOverride ?? null,
      requireGeofenceOverride: emp.requireGeofenceOverride ?? null,
      workStart: emp.workStart ?? null,
      workEnd: emp.workEnd ?? null,
      // Re-sent for the same reason as the rest: an omitted field is nulled, so toggling active
      // would silently take this employee off their shift.
      scheduleId: emp.scheduleId ?? null,
      workCycleDays: emp.workCycleDays ?? null,
      workCycleOnDays: emp.workCycleOnDays ?? null,
      workCycleAnchor: emp.workCycleAnchor ?? null,
      paperEmployer: emp.paperEmployer ?? null,
      paperSite: emp.paperSite ?? null,
      isActive: !emp.isActive,
        })
    setBusy(false)
    if (r.status === 200) void load()
    else {
      // Say which rule refused it. «Status dəyişmədi» alone read as a broken button, for a refusal that is
      // working as meant (a fellow manager, another branch) as much as for a real fault.
      const code = r.data && typeof r.data === 'object' && 'error' in r.data ? String(r.data.error) : undefined
      setErr(activeRefusalText(code) ?? 'Status dəyişmədi')
    }
  }

  async function onRevokeDevice(devId: string) {
    if (!window.confirm('Bu cihaz ləğv edilsin? Növbəti skan işləməyəcək.')) return
    setBusy(true)
    await revokeDeviceBinding(devId)
    setBusy(false)
    void load()
  }

  // --- attendance correction (record edit / create / clear checkout) ----------
  const toInput = (iso: string | null) => {
    // Company timezone in both directions — see toCompanyInputValue.
    return iso ? toCompanyInputValue(iso) : ''
  }
  const fromInput = (local: string) => (local ? fromCompanyInputValue(local) : undefined)

  function startEditRecord(r: AttendanceRecord) {
    setEditRecId(r.recordId)
    setEditIn(toInput(r.checkInAtUtc))
    setEditOut(toInput(r.checkOutAtUtc))
    setRecErr(null)
  }

  async function saveEditRecord() {
    if (!editRecId) return
    const reason = await askReason({ title: 'Qeyd dəyişdirilsin?', detail: 'Giriş və çıxış vaxtı yeni dəyərlərlə yazılacaq.', confirmLabel: 'Yadda saxla' })
    if (!reason) return
    setRecBusy(true); setRecErr(null)
    const { status, data } = await adminUpdateRecord(editRecId, fromInput(editIn), fromInput(editOut), reason)
    setRecBusy(false)
    if (status === 200) { setEditRecId(null); void load() }
    else if (status === 202) { setEditRecId(null); setRecNote(AWAITING_APPROVAL) }
    else setRecErr(correctionError(data, 'Qeyd dəyişmədi', CREATE_ERROR))
  }

  async function clearCheckout(recordId: string) {
    const reason = await askReason({ title: 'Çıxış qeydi silinsin?', detail: 'İşçi yenidən çıxış edə biləcək.', confirmLabel: 'Çıxışı sil' })
    if (!reason) return
    setRecBusy(true); setRecErr(null)
    const { status, data } = await adminClearCheckout(recordId, reason)
    setRecBusy(false)
    if (status === 200) void load()
    else if (status === 202) setRecNote(AWAITING_APPROVAL)
    else setRecErr(correctionError(data, 'Çıxış silinmədi', { ...CREATE_ERROR, ...UNDO_ERROR }))
  }

  /**
   * Removes a whole day, not just its times.
   *
   * Only for a row that records nothing real — the classic one is a night worker's morning double
   * scan, which opens a day they were asleep for and closes it seven minutes later. That row then
   * refuses their next scan ("gün artıq bağlanıb"), and editing cannot clear it: any times on that
   * date keep the refusal. The confirm spells out that it cannot be undone, because it cannot.
   */
  async function deleteRecord(r: AttendanceRecord) {
    const when = `${fmtDate(r.attendanceDate)} ${fmtTime(r.checkInAtUtc)}${r.checkOutAtUtc ? `–${fmtTime(r.checkOutAtUtc)}` : ''}`
    const reason = await askReason({
      title: `${when} qeydi tamamilə silinsin?`,
      detail: 'Geri qaytarmaq mümkün deyil. Giriş şəkli də silinir. Yalnız heç bir işi əks etdirməyən səhv qeydlər üçün istifadə edin — saatı düzəltmək lazımdırsa «Redaktə» edin.',
      confirmLabel: 'Qeydi sil',
      danger: true,
    })
    if (!reason) return
    setRecBusy(true); setRecErr(null)
    const { status, data } = await adminDeleteRecord(r.recordId, reason)
    setRecBusy(false)
    if (status === 200) void load()
    else setRecErr(correctionError(data, 'Qeyd silinmədi', CREATE_ERROR))
  }

  async function viewRecordPhoto(r: AttendanceRecord) {
    setPhotoBusyId(r.recordId)
    setRecErr(null)
    // URLs are short-lived — fetch fresh each open, never cache.
    const { status, data } = await getPhotoUrl(r.recordId)
    setPhotoBusyId(null)
    if (status === 200 && data && 'hasPhoto' in data) {
      if (!data.checkInPhotoUrl) { setRecErr('Bu gün üçün şəkil yoxdur'); return }
      setPhotoModal({ title: `${emp?.fullName ?? ''} · ${fmtDate(r.attendanceDate)}`, photo: data })
    } else {
      setRecErr('Şəkil açılmadı')
    }
  }

  /** «Çıxış selfisi»: a flagged exit's photograph beside the reference, in the same modal. */
  async function viewExitPhoto(r: AttendanceRecord) {
    setPhotoBusyId(`exit:${r.recordId}`)
    setRecErr(null)
    const { status, data } = await getCheckOutPhotoUrl(r.recordId)
    setPhotoBusyId(null)
    if (status === 200 && data && 'hasPhoto' in data && data.checkOutPhotoUrl) {
      setPhotoModal({
        title: `${emp?.fullName ?? ''} · ${fmtDate(r.attendanceDate)}`,
        caption: 'Çıxış',
        photo: {
          hasPhoto: true,
          checkInPhotoUrl: data.checkOutPhotoUrl,
          checkInPhotoTakenAtUtc: data.checkOutPhotoTakenAtUtc,
          referencePhotoUrl: data.referencePhotoUrl,
          faceMatchScore: data.faceMatchScore,
          faceMatchStatus: data.faceMatchStatus,
        },
      })
    } else {
      setRecErr(status === 410 ? 'Çıxış şəklinin saxlanma müddəti bitib' : 'Çıxış şəkli açılmadı')
    }
  }

  async function createRecord() {
    // The record keeps the date the shift BEGAN; only the check-out may fall on the next morning.
    // See manualRecordTimes — a night built from one date is what made this form refuse nights.
    const times = manualRecordTimes(crDate, crIn, crOut || undefined)
    if (!emp || !times) { setRecErr('Tarix və giriş vaxtı seçin'); return }
    const reason = await askReason({ title: 'Qeyd əlavə edilsin?', detail: 'İşçinin skan etmədiyi gün üçün əl ilə qeyd yazılır.', confirmLabel: 'Əlavə et' })
    if (!reason) return
    setRecBusy(true); setRecErr(null)
    const { status, data } = await adminCreateRecord(emp.id, times.date, times.checkInIso, times.checkOutIso, reason)
    setRecBusy(false)
    if (status === 200 || status === 202) {
      setShowCreate(false); setCrDate(''); setCrIn(''); setCrOut('')
      if (status === 202) setRecNote(AWAITING_APPROVAL)
      else void load()
    } else {
      setRecErr(correctionError(data, status === 403 ? CREATE_ERROR.Forbidden : 'Qeyd yaradılmadı', CREATE_ERROR))
    }
  }

  if (loading) return <p className="muted" style={{ padding: 24 }}>Yüklənir…</p>
  if (notFound || !emp)
    return (
      <div style={{ padding: 24 }}>
        <p className="muted">İşçi tapılmadı.</p>
        <Link to="/admin/employees" className="btn" style={{ marginTop: 12 }}>← İşçilər</Link>
      </div>
    )

  const recent = [...records].sort((a, b) => (a.attendanceDate < b.attendanceDate ? 1 : -1)).slice(0, 12)

  // What «Yarat» will actually write, shown before it is pressed — a night silently becoming a
  // next-morning check-out is exactly the kind of helpfulness that must be visible to be trusted.
  const crTimes = manualRecordTimes(crDate, crIn, crOut || undefined)

  return (
    <div style={{ display: 'flex', flexDirection: 'column', gap: 16 }}>
      {reasonDialog}
      <Link to="/admin/employees" className="btn btn-sm" style={{ alignSelf: 'flex-start' }}>← İşçilər</Link>

      {/* Header */}
      <div className="card card-pad">
        {/* Identity on the left, actions on the right — the shape every account page has, so the eye
            knows where the buttons are before reading. The status chips sit UNDER the name with the
            things they describe, not floated off to the far edge where they lined up with nothing. */}
        <div style={{ display: 'flex', gap: 16, alignItems: 'flex-start', flexWrap: 'wrap' }}>
          <div style={{ width: 56, height: 56, borderRadius: '50%', background: 'var(--leaf-bg)', color: 'var(--leaf-d)', display: 'flex', alignItems: 'center', justifyContent: 'center', fontWeight: 800, fontSize: 20, flexShrink: 0 }}>
            {initials(emp.fullName)}
          </div>
          <div style={{ minWidth: 0, flex: '1 1 200px' }}>
            <div style={{ fontFamily: 'Manrope,sans-serif', fontWeight: 800, fontSize: 20, color: 'var(--c900)', lineHeight: 1.2 }}>
              {emp.fullName}{emp.fatherName ? ` ${emp.fatherName}` : ''}
            </div>
            <div className="muted" style={{ fontSize: 13, marginTop: 3 }}>
              {[emp.position, emp.locationName].filter(Boolean).join(' · ') || '—'}
              <span style={{ fontFamily: "'IBM Plex Mono',monospace", fontSize: 11, color: 'var(--c400)', marginLeft: 8, whiteSpace: 'nowrap' }}>ID {emp.id.slice(0, 8)}</span>
            </div>
            <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap', alignItems: 'center', marginTop: 9 }}>
              <span className="tag">{roleLabels.nameOf(emp.id, emp.role)}</span>
              <span className={`badge ${emp.isActive ? 'b-present' : 'b-absent'}`}>{emp.isActive ? 'Aktiv' : 'Deaktiv'}</span>
              {!emp.activated && <span className="badge b-late">Aktivləşməyib</span>}
              <span className={`badge ${emp.hasDevice ? 'b-device' : 'b-nodevice'}`}>{emp.hasDevice ? 'Cihaz bağlı' : 'Cihaz yox'}</span>
            </div>
            {/* Who switched the account off, and when — the question a locked-out person's manager asks first. */}
            {deactivatedLine(emp.isActive, emp.activationChange) && (
              <div className="muted" style={{ fontSize: 12, marginTop: 6 }}>{deactivatedLine(emp.isActive, emp.activationChange)}</div>
            )}
          </div>

          {/* Actions. Every one of these is refused server-side for a card this caller may not act on —
              a manager opening a peer's or their branch admin's card. Showing them anyway would turn a
              deliberate boundary into what looks like a broken button.
              One primary (the thing most people came to do), the rest outlined; the destructive one is
              outlined in clay so it is recognisable without competing with «Redaktə et». */}
          <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap', alignItems: 'center', justifyContent: 'flex-end', flex: '1 1 auto', marginLeft: 'auto' }}>
            {!manageable && (
              <span className="muted" style={{ fontSize: 13 }}>
                {/* Precise, because the line used to be wrong in the direction that matters: a
                    manager CAN roster a colleague at their own branch (the card below), and telling
                    them they may only look sent them to ask an admin for something they could do. */}
                {canResetPin
                  ? 'Bu hesabın məlumatlarını dəyişə bilmirsiniz — PIN sıfırlaya və növbə əvəzləməsi yaza bilərsiniz.'
                  : 'Bu hesabın məlumatlarını dəyişə bilmirsiniz — növbə əvəzləməsi yaza bilərsiniz.'}
              </span>
            )}
            {/* A manager edits from their OWN roster; the admin one is not theirs to open, and
                sending them there landed on a page that renders its 403 as "no employees". */}
            {manageable && (
              <button
                className="btn btn-primary btn-sm"
                // One staff list for both since Phase 4, and it opens a manager's edit from their own
                // card. The old manager address redirected without the ?edit= and opened nothing.
                onClick={() => navigate(`/admin/employees?edit=${emp.id}`)}
              >
                Redaktə et
              </button>
            )}
            {/* Never on one's own card: the reset ends this very session and the temporary PIN vanishes
                with it — an admin locked themselves out that way. Their own PIN is «PIN dəyiş». */}
            {canResetPin && emp.id !== myId && (
              <button className="btn btn-sm" disabled={busy || !emp.activated} onClick={() => void onResetPin()}>PIN sıfırla</button>
            )}
            {/* Re-invite mints an activation link and has no manager endpoint; offering it would
                only ever 403. A manager reissues a temporary PIN instead, which they can do. */}
            {!emp.activated && !isManager && (
              <button className="btn btn-sm" disabled={busy} onClick={() => void onReinvite()}>Dəvət linki</button>
            )}
            {manageable && !colleague && canDeactivate && (
              <button className={`btn btn-sm ${emp.isActive ? 'btn-outline-danger' : ''}`} disabled={busy} onClick={() => void onToggleActive()}>
                {emp.isActive ? 'Deaktiv et' : 'Aktiv et'}
              </button>
            )}
          </div>
        </div>

        {err && <div className="fb fb-err" style={{ marginTop: 12 }}><IconX /><span>{err}</span></div>}
        {pin && (
          <div className="fb fb-ok" style={{ marginTop: 12 }}>
            <IconCheck /><span>Yeni müvəqqəti PIN: <b style={{ fontFamily: 'IBM Plex Mono,monospace' }}>{pin}</b> — işçiyə verin, ilk girişdə dəyişəcək.</span>
          </div>
        )}
        {invite && (
          <div className="fb fb-info" style={{ marginTop: 12 }}>
            <span>Aktivləşdirmə linki: <span className="link-box" style={{ display: 'inline-block', marginTop: 6 }}>{invite.activationUrl}</span></span>
          </div>
        )}
      </div>

      {/* This month */}
      <div className="card card-pad">
        <div className="card-title">Bu ay</div>
        {summary ? (
          <>
            {/* Seven tiles (up to ten) that must read as ONE row, not a ragged two. 104px is the narrowest
                «Məzuniyyət» still fits at this size, and seven of them sit in one line beside the
                sidebar on anything wider than ~1130px (7×104 + 6×8 = 776px).
                Tone per tile: the two that only go up are always alive; the three that are trouble
                fall silent at zero — a grey «Qayıb 0» is the good news it should be — and colour
                up only when there is something to look at. */}
            <div className="stat-grid" style={{ marginBottom: 0, gridTemplateColumns: 'repeat(auto-fit, minmax(104px, 1fr))', gap: 8 }}>
              <Stat label="İş günü" value={summary.workDays} metric="workDays" tone="good" open={openMetric} onOpen={setOpenMetric} />
              <Stat label="Saat" value={summary.totalWorkedHours.toFixed(1)} metric="hours" tone="good" open={openMetric} onOpen={setOpenMetric} />
              <Stat label="Gecikmə" value={summary.lateCount} metric="late" tone="warn" open={openMetric} onOpen={setOpenMetric} />
              <Stat label="Qayıb" value={summary.absentDays} metric="absent" tone="bad" open={openMetric} onOpen={setOpenMetric} />
              <Stat label="Natamam" value={summary.incompleteDays} metric="incomplete" tone="warn" open={openMetric} onOpen={setOpenMetric} />
              {/* «Məzuniyyət» alone now — sick has its own tile. The combined tile disagreed with the
                  list that opens beneath it, which names each day by its real type. */}
              <Stat label="Məzuniyyət" value={summary.vacationDays ?? summary.leaveDays} metric="leave" open={openMetric} onOpen={setOpenMetric} />
              {(summary.sickDays ?? 0) > 0 && (
                <Stat label="Xəstəlik" value={summary.sickDays ?? 0} metric="sick" open={openMetric} onOpen={setOpenMetric} />
              )}
              {(summary.unpaidDays ?? 0) > 0 && (
                <Stat label="Ödənişsiz" value={summary.unpaidDays ?? 0} metric="unpaid" open={openMetric} onOpen={setOpenMetric} />
              )}
              <Stat label="İcazə" value={summary.permissionDays} metric="permission" open={openMetric} onOpen={setOpenMetric} />
              {/* Hourly leave, in hours, beside «Saat» — never inside it. Hidden at zero, like Ezamiyyət. */}
              {(summary.hourlyLeaveHours ?? 0) > 0 && (
                <Stat label="Saatlıq icazə" value={(summary.hourlyLeaveHours ?? 0).toFixed(1)} metric="hourlyLeave" open={openMetric} onOpen={setOpenMetric} />
              )}
              {/* Apart from leave: on Ezamiyyət the person WAS working, away from a poster.
                  Folded into the leave figure, a driver on a month-long route read as a month
                  of annual holiday on their own card. Hidden at zero — most people never have one. */}
              {summary.tripDays > 0 && (
                <Stat label="Ezamiyyət" value={summary.tripDays} metric="trip" open={openMetric} onOpen={setOpenMetric} />
              )}
              {/* A rest day a manager GRANTED. It landed in no tile at all — not İş günü, not Qayıb,
                  not Məzuniyyət — so somebody filed one and then opened the card to find the month
                  unchanged. It is not leave and must never join «Məzuniyyət»; the figure was already
                  on the payload and simply read by nothing. Hidden at zero, like Ezamiyyət. */}
              {(summary.restDays ?? 0) > 0 && (
                <Stat label="İstirahət" value={summary.restDays ?? 0} metric="rest" open={openMetric} onOpen={setOpenMetric} />
              )}
            </div>
            {openMetric && <MetricBreakdown metric={openMetric} days={monthDays} onClose={() => setOpenMetric(null)} />}
          </>
        ) : (
          <p className="muted" style={{ fontSize: 13 }}>
            {failed.summary != null ? listFailureText(failed.summary) : 'Bu ay üçün məlumat yoxdur.'}
          </p>
        )}
      </div>

      {/* The days this person worked somebody else's shift. Sits with how their days are DECIDED,
          directly under the month figures it changes — not down among the address fields. */}
      {id && mayRoster && <ShiftOverridesCard employeeId={id} onChanged={() => void load()} />}

      {/* «Mövcudluq yoxlaması» — random «where are you» questions for one person, for a limited time. */}
      {id && mayCheckPresence && <PresenceChecksCard employeeId={id} />}

      {/* Personal */}
      {/* Roles and where — for whoever the access API admits: the admin, and anybody whose role carries
          «assignments.view» (the server narrows it to their own area). */}
      {(role === 'Admin' || access?.permissions.some((p) => p.key === 'assignments.view')) && emp && (
        <PersonAccessCard employeeId={emp.id} fullName={emp.fullName} />
      )}

      <div className="card card-pad">
        <div className="card-title">Şəxsi məlumat</div>
        <div className="form-row cols2" style={{ marginBottom: 0 }}>
          <Field label="Ata adı" value={emp.fatherName} />
          <Field label="Doğum tarixi" value={emp.birthDate ? emp.birthDate.split('-').reverse().join('.') : emp.birthYear ? String(emp.birthYear) : null} />
          <Field label="Telefon" value={fmtPhone(emp.phoneNumber)} href={telHref(emp.phoneNumber)} />
          <Field label="Email" value={emp.email} href={emp.email ? `mailto:${emp.email}` : undefined} />
          <Field label="İş saatı" value={emp.workStart && emp.workEnd ? `${emp.workStart} – ${emp.workEnd}` : 'Filialın saatı'} />
          <Field label="Qeydiyyat" value={emp.createdAtUtc ? fmtDate(emp.createdAtUtc.slice(0, 10)) : null} />
        </div>
      </div>

      {/* «Əmək müddəti» — the dates the payroll prorates a part month by (audit DAT-003). The admin's card only: the
          manager's single-person endpoint carries neither these nor the salary they prorate. */}
      {!isManager && (
        <EmploymentDatesCard
          employeeId={emp.id}
          hireDate={emp.hireDate}
          terminationDate={emp.terminationDate}
          isActive={emp.isActive}
          fullName={emp.fullName}
          locationName={emp.locationName}
          canEdit={mayEditEmployment}
          onSaved={(hireDate, terminationDate) => setEmp((e) => (e ? { ...e, hireDate, terminationDate } : e))}
        />
      )}

      {/* «HR məlumatları» — what the dates above add up to, and the prior service from a document. Reloads when they
          change above; hides itself if the server refuses it. */}
      {mayViewHr && (
        <HrProfileCard
          employeeId={emp.id}
          hireDate={emp.hireDate}
          terminationDate={emp.terminationDate}
          fullName={emp.fullName}
          position={emp.position}
          locationName={emp.locationName}
        />
      )}

      {/* No standing photo card here on purpose: a selfie is opened only where there is a REASON to
          look — a face-flagged check-in (the "Şəklə bax" button below) or the Foto audit screen.
          A profile that greets whoever opens it with the person's face turns an anti-fraud record
          into casual browsing of staff photos. */}

      {/* Recent attendance — with in-place correction, so a wrong day is fixed here, not from the list. */}
      <div className="card card-pad">
        <div style={{ display: 'flex', alignItems: 'center', gap: 10, marginBottom: 10 }}>
          <div className="card-title" style={{ margin: 0 }}>Son davamiyyət</div>
          {/* Gated on the same thing the server gates it on — may this caller act on this person —
              and no longer on «not a manager». AdminAttendanceController.Create was opened to branch
              managers for the case that actually happens: somebody leaves their phone at home and
              never scans, so there is no record to correct and the person who knows they were at work
              is the manager who saw them. This button stayed hidden anyway, so the manager had to ask
              an admin for every one — which is how «gecə növbədən çıxdığı günü necə qeyd edim»
              reached the owner. */}
          {manageable && mayCorrect && (
            <button className="btn btn-sm" style={{ marginLeft: 'auto' }} onClick={() => { setShowCreate((v) => !v); setRecErr(null) }}>
              + Qeyd əlavə et
            </button>
          )}
        </div>

        {recErr && <div className="fb fb-err" style={{ marginBottom: 10 }}><IconX /><span>{recErr}</span></div>}
        {recNote && <div className="fb fb-ok" style={{ marginBottom: 10 }}><span>{recNote}</span></div>}

        {showCreate && (
          <div className="card card-pad" style={{ marginBottom: 12, background: 'var(--c50)' }}>
            <div className="form-row cols2">
              <div><label className="form-label">Tarix</label><input className="inp" type="date" value={crDate} onChange={(e) => setCrDate(e.target.value)} /></div>
              <div><label className="form-label">Giriş</label><input className="inp" type="time" value={crIn} onChange={(e) => setCrIn(e.target.value)} /></div>
            </div>
            <div style={{ maxWidth: 200, marginBottom: 12 }}>
              <label className="form-label">Çıxış (istəyə bağlı)</label>
              <input className="inp" type="time" value={crOut} onChange={(e) => setCrOut(e.target.value)} />
              <div className="muted" style={{ fontSize: 11, marginTop: 4 }}>
                Gecə növbəsi üçün səhər saatını yazın — ertəsi gün sayılır.
              </div>
            </div>

            {crTimes && (
              <div className="fb fb-info" style={{ marginBottom: 12, fontSize: 12.5, alignItems: 'center' }}>
                <span>
                  <b>{fmtDate(crTimes.date)} {crIn}</b>
                  {crTimes.checkOutIso ? (
                    <> → <b>{fmtDate(crTimes.outDate)} {crOut}</b> · {fmtDuration(crTimes.checkInIso, crTimes.checkOutIso)}</>
                  ) : (
                    <> · çıxış yazılmır, gün açıq qalacaq</>
                  )}
                  {crTimes.overnight && <> · <b>gecə növbəsi</b></>}
                </span>
              </div>
            )}

            <div style={{ display: 'flex', gap: 8 }}>
              <button className="btn btn-primary btn-sm" disabled={recBusy} onClick={() => void createRecord()}>{recBusy ? 'Yaradılır…' : 'Yarat'}</button>
              <button className="btn btn-sm" onClick={() => setShowCreate(false)}>Ləğv et</button>
            </div>
          </div>
        )}

        {recent.length === 0 ? (
          <p className="muted" style={{ fontSize: 13 }}>
            {failed.attendance != null ? listFailureText(failed.attendance) : 'Qeyd yoxdur.'}
          </p>
        ) : (
          <div className="tbl-wrap tbl-cards">
            <table>
              <thead>
                <tr><th>Tarix</th><th>Status</th><th>Giriş</th><th>Çıxış</th><th>Müddət</th><th></th></tr>
              </thead>
              <tbody>
                {recent.map((r) => (
                  // The edit row is matched on the record id — and a «səyyar» day HAS no record, so
                  // its id is empty and every such row matched at once: opening the editor on one
                  // opened it on all of them, showing the same times in each, and saving PUT to an
                  // empty guid and answered «Qeyd dəyişmədi». The isFieldDay guard is what makes the
                  // comparison meaningful; the key below stops React reusing rows for the same reason.
                  !r.isFieldDay && editRecId === r.recordId ? (
                    <tr key={r.recordId}>
                      <td data-label="Tarix">{fmtDate(r.attendanceDate)}</td>
                      <td colSpan={3} data-label="Düzəliş">
                        <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap', alignItems: 'center' }}>
                          <input className="inp" style={{ width: 200 }} type="datetime-local" value={editIn} onChange={(e) => setEditIn(e.target.value)} />
                          <input className="inp" style={{ width: 200 }} type="datetime-local" value={editOut} onChange={(e) => setEditOut(e.target.value)} />
                        </div>
                      </td>
                      <td></td>
                      <td>
                        <div style={{ display: 'flex', gap: 6, justifyContent: 'flex-end' }}>
                          <button className="btn btn-primary btn-sm" disabled={recBusy} onClick={() => void saveEditRecord()}>Yadda saxla</button>
                          <button className="btn btn-sm" onClick={() => setEditRecId(null)}>Ləğv</button>
                        </div>
                      </td>
                    </tr>
                  ) : (
                    <tr key={r.isFieldDay ? `f:${r.attendanceDate}` : r.recordId}>
                      <td data-label="Tarix">
                        {fmtDate(r.attendanceDate)}
                        {/* No poster scan at all — the times come from a field visit, and there is no
                            AttendanceRecord here to edit, close or delete. Said on the row, with
                            where to go instead, because the buttons being absent explains nothing. */}
                        {r.isFieldDay && (
                          <div style={{ fontSize: 11, marginTop: 2, color: 'var(--leaf-d)' }}>
                            📍 Səyyar iş günü — «Sahə ziyarətləri»ndən redaktə olunur
                          </div>
                        )}
                        {r.manualByName && (
                          <div style={{ fontSize: 11, marginTop: 2, color: 'var(--amber)' }}>Əl ilə daxil edilib · {r.manualByName}</div>
                        )}
                        {/* The person fixed this day themselves — only possible where nobody else could;
                            the old times and the reason are kept on «Öz düzəlişləri». */}
                        {r.selfCorrected && (
                          <div style={{ fontSize: 11, marginTop: 2, color: 'var(--clay)', fontWeight: 700 }}>
                            Öz düzəlişi — işçi bu günü özü düzəldib
                          </div>
                        )}
                        {r.closedByFieldVisit && (
                          <div style={{ fontSize: 11, marginTop: 2, color: 'var(--c600)' }}>📍 Ərazi çıxışı ilə bağlandı</div>
                        )}
                      </td>
                      <td data-label="Status"><RecordBadge r={r} /></td>
                      <td className="mono" data-label="Giriş">{fmtTime(r.checkInAtUtc)}</td>
                      <td className="mono" data-label="Çıxış">
                        {fmtTime(r.checkOutAtUtc)}
                        {/* «Çıxış selfisi»: the exit's own face check — a missing selfie with its reason, never a tick. */}
                        {r.checkOutAtUtc && !r.isFieldDay && (
                          <ExitCheckTag
                            status={r.checkOutFaceMatchStatus}
                            score={r.checkOutFaceMatchScore}
                            missing={r.checkOutPhotoMissing}
                            moduleOn={exitModuleOn}
                          />
                        )}
                      </td>
                      <td className="mono" data-label="Müddət">{r.checkInAtUtc && r.checkOutAtUtc ? fmtDuration(r.checkInAtUtc, r.checkOutAtUtc) : '—'}</td>
                      <td>
                        <div style={{ display: 'flex', gap: 6, justifyContent: 'flex-end' }}>
                          {/* Menecer də baxa bilir (2026-09-04) — amma yalnız idarə etdiyi adamların:
                              server `LocationScopeRules` ilə əhatəni yoxlayır. Səyyar gündə düymə
                              yoxdur, çünki şəkil qeydə bağlıdır və belə gündə qeyd yoxdur. */}
                          {r.checkInAtUtc && !r.isFieldDay && mayViewPhotos && (
                            <button className="btn btn-sm" disabled={photoBusyId === r.recordId} onClick={() => void viewRecordPhoto(r)}>
                              <IconCamera /> {photoBusyId === r.recordId ? '…' : 'Şəklə bax'}
                            </button>
                          )}
                          {/* Every exit whose selfie is in storage, whatever its verdict, while the company has the
                              module on (owner, 08.12.2026) — the server checks the same, with the photo right and the
                              scope. A photo past its retention answers «müddəti bitib». */}
                          {!r.isFieldDay && mayViewPhotos
                            && exitCheckView(r.checkOutFaceMatchStatus, r.checkOutFaceMatchScore, r.checkOutPhotoMissing, !!r.hasCheckOutPhoto, exitModuleOn)?.canOpen && (
                            <button className="btn btn-sm" disabled={photoBusyId === `exit:${r.recordId}`} onClick={() => void viewExitPhoto(r)}>
                              <IconCamera /> {photoBusyId === `exit:${r.recordId}` ? '…' : 'Çıxış şəkli'}
                            </button>
                          )}
                          {/* Every control here addresses an AttendanceRecord by id. A field day has
                              none — the id is empty — so these would 404 rather than do nothing
                              visible, which is exactly what happened: a staff member typed the right
                              times into the wrong screen and got «Qeyd dəyişmədi» four times. */}
                          {/* …and only where this viewer may correct the day — the same `manageable` the
                              «+ Qeyd əlavə et» button above already waits on. A manager's own day and a
                              fellow manager's were offered all three and refused with a bare error. */}
                          {!r.isFieldDay && manageable && mayCorrect && (
                            <>
                              <button className="btn btn-sm" onClick={() => startEditRecord(r)}>Redaktə</button>
                              {r.checkOutAtUtc && <button className="btn btn-sm" onClick={() => void clearCheckout(r.recordId)}>Çıxışı sil</button>}
                              {/* Last, and worded as the whole day: next to "Çıxışı sil" it must not
                                  read as another way of clearing a time. */}
                              <button className="btn btn-sm btn-danger" disabled={recBusy}
                                      onClick={() => void deleteRecord(r)}>Günü sil</button>
                            </>
                          )}
                        </div>
                      </td>
                    </tr>
                  )
                ))}
              </tbody>
            </table>
          </div>
        )}
      </div>

      {/* This person's line in the IT equipment register. Read-only here — the register is edited
          in one place, where the whole list is in view. Shows nothing unless the register's name was
          linked to this staff record.
          Admin only, like the register itself: a manager would get an empty card whose one button
          leads somewhere they cannot open. */}
      {!isManager && (
      <div className="card card-pad">
        <div className="card-title" style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
          <span>Kompüter avadanlığı</span>
          <Link to="/admin/equipment" className="btn btn-sm"><IconLaptop /> Kompüter inventarizasiyası</Link>
        </div>
        {equipment.length === 0 ? (
          <p className="muted" style={{ fontSize: 13 }}>
            İnventarizasiya siyahısında bu işçiyə bağlı sətir yoxdur.
          </p>
        ) : (
          <div className="tbl-wrap">
            <table>
              <thead>
                <tr><th>Avadanlıq</th><th>Sistem bloku</th><th>Monitor</th><th>Digər avadanlıq</th></tr>
              </thead>
              <tbody>
                {equipment.map((r) => (
                  <tr key={r.id}>
                    <td style={{ whiteSpace: 'pre-line', minWidth: 200 }}>{r.equipment ?? '—'}</td>
                    <td style={{ whiteSpace: 'pre-line' }} className="muted">{r.systemUnit ?? '—'}</td>
                    <td style={{ whiteSpace: 'pre-line' }} className="muted">{r.monitor ?? '—'}</td>
                    <td style={{ whiteSpace: 'pre-line' }} className="muted">{r.otherEquipment ?? '—'}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </div>
      )}

      {/* Devices */}
      <div className="card card-pad">
        <div className="card-title">Cihazlar</div>
        {devices.length === 0 ? (
          <p className="muted" style={{ fontSize: 13 }}>
            {failed.devices != null ? listFailureText(failed.devices) : 'Bağlı cihaz yoxdur.'}
          </p>
        ) : (
          <div style={{ display: 'flex', flexDirection: 'column', gap: 8 }}>
            {devices.map((d) => (
              <div key={d.id} style={{ display: 'flex', alignItems: 'center', gap: 10, justifyContent: 'space-between', flexWrap: 'wrap' }}>
                <div style={{ display: 'flex', alignItems: 'center', gap: 8, minWidth: 0 }}>
                  <IconPhone />
                  <div style={{ minWidth: 0 }}>
                    <div style={{ fontWeight: 600, fontSize: 13 }}>{d.deviceLabel ?? 'Cihaz'}</div>
                    <div className="muted" style={{ fontSize: 11 }}>{d.boundVia} · {fmtDate(d.boundAtUtc.slice(0, 10))}</div>
                  </div>
                </div>
                {manageable && (
                  <button className="btn btn-danger btn-sm" disabled={busy} onClick={() => void onRevokeDevice(d.id)}>Ləğv et</button>
                )}
              </div>
            ))}
          </div>
        )}
      </div>

      {photoModal && (
        <PhotoCompareModal
          title={photoModal.title}
          referenceUrl={photoModal.photo.referencePhotoUrl}
          checkInUrl={photoModal.photo.checkInPhotoUrl}
          checkInTakenAtUtc={photoModal.photo.checkInPhotoTakenAtUtc}
          faceMatchStatus={photoModal.photo.faceMatchStatus}
          faceMatchScore={photoModal.photo.faceMatchScore}
          photoCaption={photoModal.caption}
          onClose={() => setPhotoModal(null)}
        />
      )}
    </div>
  )
}

/**
 * How a month tile should feel. `good` counts what was done and is always alive; `warn` and `bad`
 * count what went wrong, so at zero they step back to grey (nothing to see) and at anything else they
 * take their colour; `info` is a leave-type figure — neither good nor bad, just a fact.
 */
type StatTone = 'good' | 'warn' | 'bad' | 'info'

function Stat({ label, value, metric, tone = 'info', open, onOpen }: {
  label: string; value: string | number; metric: string; tone?: StatTone
  open: string | null; onOpen: (m: string | null) => void
}) {
  const active = open === metric
  const zero = Number(value) === 0
  const quiet = (tone === 'warn' || tone === 'bad') && zero
  const stripe = quiet ? '' : tone === 'good' ? 'leaf' : tone === 'warn' ? 'amber' : tone === 'bad' ? 'clay' : 'slate'
  const valueColor = quiet ? 'var(--c400)' : tone === 'warn' ? 'var(--amber)' : tone === 'bad' ? 'var(--clay)' : 'var(--c900)'
  return (
    <div
      className={`stat-card ${stripe}`}
      onClick={() => onOpen(active ? null : metric)}
      style={{
        cursor: 'pointer', padding: '12px 14px', borderRadius: 14,
        background: quiet ? 'var(--c50)' : undefined,
        boxShadow: active ? '0 0 0 2px var(--leaf)' : quiet ? 'none' : undefined,
      }}
    >
      <div className="stat-lbl" style={{ color: quiet ? 'var(--c400)' : undefined }}>{label}</div>
      <div className="stat-val" style={{ fontSize: 24, color: valueColor }}>{value}</div>
    </div>
  )
}

const METRIC_LABEL: Record<string, string> = {
  workDays: 'İş günləri', hours: 'İş saatları', late: 'Gecikmələr',
  absent: 'Qayıb günləri', incomplete: 'Natamam günlər',
  leave: 'Məzuniyyət', sick: 'Xəstəlik', unpaid: 'Ödənişsiz məzuniyyət',
  permission: 'İcazə', trip: 'Ezamiyyət', hourlyLeave: 'Saatlıq icazə',
}

/**
 * The days behind a tile.
 *
 * Two defects lived here. «Ezamiyyət» had a tile and NO case, so pressing it opened an empty list
 * under a non-zero number — the screen contradicted itself. And «leave» matched every OnLeave day
 * plus every Permission day, so the tile's figure and the list beneath it were counting different
 * things the moment a person had both.
 *
 * Each metric now filters on the leave TYPE, the same field the badge reads, so a tile and its list
 * can no longer disagree.
 */
function daysForMetric(days: EmployeeDay[], metric: string): EmployeeDay[] {
  const ofType = (t: string) => days.filter((d) => d.status === 'OnLeave' && d.leaveType === t)
  switch (metric) {
    case 'workDays': return days.filter((d) => ['OnTime', 'Late', 'Incomplete'].includes(d.status))
    case 'hours': return days.filter((d) => d.workedMinutes > 0)
    case 'late': return days.filter((d) => d.status === 'Late')
    case 'absent': return days.filter((d) => d.status === 'Absent')
    case 'incomplete': return days.filter((d) => d.status === 'Incomplete')
    case 'leave': return ofType('Vacation')
    case 'sick': return ofType('Sick')
    case 'unpaid': return ofType('Unpaid')
    case 'permission': return days.filter((d) => d.status === 'Permission')
    case 'trip': return ofType('BusinessTrip')
    // A granted rest resolves to DayOff, not OnLeave — the one leave kind whose days are not found
    // by `ofType`. Its type now travels on the row, which is the only thing separating it from an
    // ordinary Sunday.
    case 'rest': return days.filter((d) => d.status === 'DayOff' && d.leaveType === 'Rest')
    case 'hourlyLeave': return days.filter((d) => (d.hourlyLeaveMinutes ?? 0) > 0)
    default: return []
  }
}
function dayDetail(d: EmployeeDay, metric: string): string {
  const ci = d.checkInAtUtc ? fmtTime(d.checkInAtUtc) : '—'
  const co = d.checkOutAtUtc ? fmtTime(d.checkOutAtUtc) : '—'
  if (metric === 'late') return `Giriş ${ci} · ${d.lateMinutes} dəq gecikmə`
  if (metric === 'absent') return 'Giriş yoxdur'
  if (metric === 'incomplete') return `Giriş ${ci} · çıxış yoxdur`
  if (metric === 'hours') return `${ci}–${co} · ${(d.workedMinutes / 60).toFixed(1)} saat`
  if (metric === 'hourlyLeave')
    return `${ci}–${co} · işlənib ${(d.workedMinutes / 60).toFixed(1)} saat · icazə ${((d.hourlyLeaveMinutes ?? 0) / 60).toFixed(1)} saat`
  if (['leave', 'sick', 'unpaid', 'permission', 'trip', 'rest'].includes(metric))
    return leaveVisual(d.leaveType)?.label ?? (d.status === 'Permission' ? 'İcazə' : 'Məzuniyyət')
  return `${ci}–${co}`
}
/** The days behind one tile — click "Gecikmə" and see exactly which days, with times. */
function MetricBreakdown({ metric, days, onClose }: { metric: string; days: EmployeeDay[]; onClose: () => void }) {
  const list = daysForMetric(days, metric)
  return (
    <div style={{ marginTop: 12, borderTop: '1px solid var(--c100)', paddingTop: 12 }}>
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 8 }}>
        <div style={{ fontWeight: 700, color: 'var(--c900)' }}>{METRIC_LABEL[metric]} — {list.length}</div>
        <button className="btn btn-sm" onClick={onClose}>Bağla</button>
      </div>
      {list.length === 0 ? (
        <p className="muted" style={{ fontSize: 13, margin: 0 }}>Bu ay üçün gün yoxdur.</p>
      ) : (
        <div style={{ display: 'flex', flexDirection: 'column', gap: 6 }}>
          {list.map((d) => (
            <div key={d.date} style={{ display: 'flex', alignItems: 'center', gap: 10, fontSize: 13, padding: '7px 11px', background: 'var(--c50)', borderRadius: 8 }}>
              <span style={{ fontWeight: 700, color: 'var(--c900)', minWidth: 96 }}>{fmtDate(d.date)}</span>
              <span className="muted">{dayDetail(d, metric)}</span>
            </div>
          ))}
        </div>
      )}
    </div>
  )
}

/** One labelled value. A missing one is a quiet dash, never a blank — a blank looks like a bug. */
function Field({ label, value, href }: { label: string; value: string | null; href?: string }) {
  const style = { fontSize: 14, color: value ? 'var(--c900)' : 'var(--c400)', fontVariantNumeric: 'tabular-nums' as const }
  return (
    <div>
      <div className="form-label">{label}</div>
      {value && href
        ? <a href={href} style={{ ...style, textDecoration: 'none' }}>{value}</a>
        : <div style={style}>{value || '—'}</div>}
    </div>
  )
}

/** A dialable link for a stored number — only when it is the nine digits we can vouch for. */
function telHref(raw: string | null | undefined): string | undefined {
  const digits = (raw ?? '').replace(/\D/g, '')
  return digits.length >= 9 ? `tel:+994${digits.slice(-9)}` : undefined
}
