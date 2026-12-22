import { apiRequest } from './client'
import { BULK_ROUTE, type ActivationChange } from './admin'
import type { LeaveBatchResult } from './leaves'

// A manager's own write surface. Every call is scoped server-side to the branches they oversee, so
// the client never has to (and never should) enforce scope itself — it only shows what it is given.

export interface ManagerLocation {
  id: string
  name: string
}

export interface ManagerEmployee {
  id: string
  /** The manager's own row — only ever present when the caller asked for it (the leave form does). */
  isSelf?: boolean
  /** May this manager CHANGE this row? Their branch AND plain staff — the same rule every write
   *  re-checks server-side. A colleague's row is visible and read-only. */
  manageable?: boolean
  /** May this manager reset the PIN / change the login number? Wider than `manageable`: any plain
   *  employee or fellow manager — never an admin or themself. Only the single card sends it. */
  credentialsManageable?: boolean
  /** Not ordinary staff — another manager, or the admin who clocks in at this branch. */
  isColleague?: boolean
  /** May this caller switch the person off or back on — «employees.deactivate» over their branch, which
   *  `manageable` («employees.update») does not imply. Plain staff only. The roster and the single card both
   *  send it. */
  deactivatable?: boolean
  /** The single card only: the last time the account was switched off or back on, and by whom. */
  activationChange?: ActivationChange | null
  fullName: string
  firstName: string | null
  lastName: string | null
  fatherName: string | null
  position: string | null
  /** «Sənəd üzrə» — the employer and site the paperwork names, when they differ from where the
   *  person works. Read back by the profile screen so its saves can re-send them unchanged. */
  paperEmployer?: string | null
  paperSite?: string | null
  phoneNumber: string | null
  /** Null for phone-only employees (email became optional). */
  email: string | null
  locationId: string
  locationName: string
  birthDate: string | null
  birthYear: number | null
  workStart: string | null
  workEnd: string | null
  /** The named shift they are on; set → it decides hours, days and rotation. */
  scheduleId: string | null
  /** Rotation, used only when scheduleId is null. */
  workCycleDays: number | null
  workCycleOnDays: number | null
  workCycleAnchor: string | null
  photoExempt: boolean
  canFieldCheckIn: boolean
  /** Per-person check-in mode (null = follow the branch). Read back so the edit form can send them
   *  unchanged — the shared staff page reads them from the person's own card. */
  qrlessCheckInOverride?: boolean | null
  requireGeofenceOverride?: boolean | null
  /** Read-only for a manager. Whether an account may ride on somebody else's phone is granted here in
   *  bulk over their own staff, but the per-employee edit form does not carry it — see the manager
   *  projection in ManagerController for why. */
  canShareDevice: boolean
  isActive: boolean
  activated: boolean
}

// No salary, no role — a manager sets neither, so the shape carries neither.
export interface ManagerEmployeeInput {
  fullName: string
  firstName?: string | null
  lastName?: string | null
  email: string | null
  phoneNumber: string | null
  fatherName: string | null
  position: string | null
  locationId: string
  birthDate: string | null
  birthYear: number | null
  workStart: string | null
  workEnd: string | null
  /** The named shift they are on; set → it decides hours, days and rotation. */
  scheduleId: string | null
  /** Rotation, used only when scheduleId is null. */
  workCycleDays: number | null
  workCycleOnDays: number | null
  workCycleAnchor: string | null
  photoExempt: boolean
  /** Field/mobile check-in permission — see EmployeeUpdateRequest. Round-tripped so a manager edit
   *  preserves it (managers don't toggle it in their form, mirroring photoExempt). */
  canFieldCheckIn: boolean
  /** Per-person check-in mode (null = follow the branch). Round-tripped for the same reason: a
   *  manager's edit must not silently put somebody back on their branch's setting. */
  qrlessCheckInOverride?: boolean | null
  requireGeofenceOverride?: boolean | null
  /** «Sənəd üzrə» — the employer and site the paperwork names. Round-tripped for the same reason as
   *  everything else here: an omitted field is cleared server-side, and a branch manager toggling
   *  somebody active must not wipe the note of who employs them on paper. */
  paperEmployer?: string | null
  paperSite?: string | null
  isActive: boolean
}

export function getManagerLocations() {
  return apiRequest<ManagerLocation[]>('/api/manager/locations')
}

/** A branch on the staff screen: one the caller sees people at, and whether they may add or move people there. */
export interface EmployeeBranch {
  id: string
  name: string
  canCreate: boolean
  canMove: boolean
}

/** GET /api/manager/employee-branches — the staff screen's branches, by «employees.view». Not /locations: that
 *  asks «locations.view», which a Tabelçi does not hold, and left their «İşçi əlavə et» with nothing to offer. */
export function getManagerEmployeeBranches() {
  return apiRequest<EmployeeBranch[]>('/api/manager/employee-branches')
}

export function getManagerPositions() {
  return apiRequest<{ name: string }[]>('/api/manager/positions')
}

/** `includeSelf` adds the manager's OWN row — the leave form needs it, since a manager may file their
 *  own absence. Every other screen leaves it off: those buttons refuse a non-Employee row anyway. */
export function getManagerEmployees(includeSelf = false) {
  return apiRequest<ManagerEmployee[]>(`/api/manager/employees${includeSelf ? '?includeSelf=true' : ''}`)
}

export function createManagerEmployee(input: ManagerEmployeeInput) {
  return apiRequest<{ id: string; tempPin: string } | { error: string }>('/api/manager/employees', {
    method: 'POST',
    body: input,
  })
}

/**
 * The whole card, sent back with only «active» changed — what «Deaktiv et» / «Aktiv et» sends.
 *
 * The manager update clears every field it is not given, so switching somebody off must re-send all of them:
 * their shift, rotation, check-in overrides and paperwork note stay exactly as they were. Built from the single
 * card (getManagerEmployee), never from a roster row — the card is the shape this update round-trips.
 */
export function withActive(card: ManagerEmployee, isActive: boolean): ManagerEmployeeInput {
  return {
    fullName: card.fullName,
    firstName: card.firstName,
    lastName: card.lastName,
    fatherName: card.fatherName,
    position: card.position,
    phoneNumber: card.phoneNumber,
    email: card.email || null,
    locationId: card.locationId,
    birthDate: card.birthDate ?? null,
    birthYear: card.birthYear,
    workStart: card.workStart ?? null,
    workEnd: card.workEnd ?? null,
    photoExempt: card.photoExempt === true,
    canFieldCheckIn: card.canFieldCheckIn === true,
    qrlessCheckInOverride: card.qrlessCheckInOverride ?? null,
    requireGeofenceOverride: card.requireGeofenceOverride ?? null,
    scheduleId: card.scheduleId ?? null,
    workCycleDays: card.workCycleDays ?? null,
    workCycleOnDays: card.workCycleOnDays ?? null,
    workCycleAnchor: card.workCycleAnchor ?? null,
    paperEmployer: card.paperEmployer ?? null,
    paperSite: card.paperSite ?? null,
    isActive,
  }
}

/** Why the server refused to switch somebody off or back on, in the manager's words — a refusal must say
 *  which rule it was, not «Status dəyişmədi». Undefined for a code this list does not know. */
export function activeRefusalText(code: string | undefined): string | undefined {
  switch (code) {
    case 'DeactivateNotAllowed': return 'Bu filialda işçini işdən çıxartmaq hüququnuz yoxdur'
    case 'CannotDeactivateManager': return 'Meneceri yalnız admin deaktiv edə bilər'
    case 'ManagerCannotManageRole': return 'Admini və ya öz hesabınızı deaktiv edə bilməzsiniz'
    case 'CannotManageOperator': return 'Bu hesabı deaktiv edə bilməzsiniz'
    case 'EmployeeNotFound': return 'Bu işçi sizin filiallarınızda deyil'
    case 'LocationNotManaged': return 'Bu işçi sizin filiallarınızda deyil'
    case 'PhoneAlreadyExists': return 'Bu telefon nömrəsi başqa işçidə var — nömrəni düzəldin'
    case 'EmailAlreadyExists': return 'Bu e-poçt başqa işçidə var — e-poçtu düzəldin'
    case 'NeedEmailOrPhone': return 'İşçinin telefonu və ya e-poçtu olmalıdır'
    default: return undefined
  }
}

export function updateManagerEmployee(id: string, input: ManagerEmployeeInput) {
  return apiRequest<{ id: string } | { error: string }>(`/api/manager/employees/${id}`, {
    method: 'PUT',
    body: input,
  })
}

export function resetManagerEmployeePin(id: string) {
  return apiRequest<{ id: string; tempPin: string } | { error: string }>(
    `/api/manager/employees/${id}/reset-pin`,
    { method: 'POST' },
  )
}

/** Somebody whose PIN or login number a manager may change — anywhere in the company. Only the last four
 *  digits of the number travel: enough to confirm the right person, not a company phone book. */
export interface CredentialTarget {
  id: string
  fullName: string
  position: string | null
  locationName: string
  /** A fellow manager. Resetting them hands you a PIN to their account — the screen says so first. */
  isManager: boolean
  phoneTail: string | null
  activated: boolean
}

/** Needs at least two characters; a name or part of the number. */
export function findCredentialTargets(q: string) {
  return apiRequest<CredentialTarget[]>(`/api/manager/credential-targets?q=${encodeURIComponent(q)}`)
}

export function changeManagerEmployeePhone(id: string, phoneNumber: string) {
  return apiRequest<{ id: string } | { error: string }>(`/api/manager/employees/${id}/phone`, {
    method: 'PUT',
    body: { phoneNumber },
  })
}

/** The manager's own version — same body, narrowed server-side to their branches' plain staff. */
export function bulkPermissionAsManager(
  employeeIds: string[],
  permission: 'ShareDevice' | 'FieldCheckIn',
  allowed: boolean,
) {
  return apiRequest<{ changed: number; total: number; skipped: number } | { error: string }>(
    `/api/manager/employees/bulk-permission/${BULK_ROUTE[permission]}`,
    { method: 'POST', body: { employeeIds, allowed } },
  )
}

/** ONE employee at this manager's branches — what the shared profile screen loads instead of the
 *  admin roster, which is unscoped and carries monthlySalary. */
export function getManagerEmployee(id: string) {
  return apiRequest<(ManagerEmployee & { manageable: boolean }) | { error: string }>(
    `/api/manager/employees/${id}`,
  )
}

// --- leaves ---

export interface ManagerLeave {
  id: string
  employeeId: string
  employeeName: string
  fromDate: string
  toDate: string
  type: string
  note: string | null
}

/** A name the leave form may file against: this manager's staff, their colleagues at the same
 *  branches (a fellow manager, an admin who works there) and themselves. Deliberately separate from
 *  getManagerEmployees — that one carries phone, email and birth date, which a manager has no reason
 *  to see for a peer. */
export interface LeaveSubject {
  id: string
  fullName: string
  position: string | null
  /** The person's branch — tells two people of one name apart. */
  locationName?: string | null
  isSelf: boolean
  isColleague: boolean
}

export function getLeaveSubjects() {
  return apiRequest<LeaveSubject[]>('/api/manager/leave-subjects')
}

export function getManagerLeaves(from?: string, to?: string) {
  const q = new URLSearchParams()
  if (from) q.set('from', from)
  if (to) q.set('to', to)
  const qs = q.toString()
  return apiRequest<ManagerLeave[]>(`/api/manager/leaves${qs ? `?${qs}` : ''}`)
}

export function createManagerLeave(input: {
  employeeIds: string[]
  fromDate: string
  toDate: string
  type: string
  note: string | null
}) {
  return apiRequest<LeaveBatchResult | { error: string; skipped?: LeaveBatchResult['skipped'] }>(
    '/api/manager/leaves',
    {
      method: 'POST',
      body: { ...input, employeeId: input.employeeIds[0] },
    },
  )
}

export function deleteManagerLeave(id: string) {
  return apiRequest<{ deleted: string } | { error: string }>(`/api/manager/leaves/${id}`, {
    method: 'DELETE',
  })
}

/** The named shifts, read-only — a manager assigns people to a shift but does not define one. */
export interface ManagerSchedule {
  id: string
  name: string
  /** The branch this shift belongs to, or null for one the whole company shares — as on the admin's list. */
  locationId: string | null
  /** Resolved for display; null for a company-wide shift. */
  locationName: string | null
  shiftStart: string
  shiftEnd: string
  lateThresholdMinutes: number
  workDaysMask: number
  workCycleDays: number | null
  workCycleOnDays: number | null
  workCycleAnchor: string | null
  isOvernight: boolean
  /** Days whose hours differ, keyed by day number as a string ("0" = Sunday … "6" = Saturday). */
  dayHours: Record<string, { start: string; end: string }>
  /** «Elastik qrafik» — see Schedule.isFlexible in api/admin. */
  isFlexible?: boolean
  flexibleNormMinutes?: number | null
  flexibleNormPeriod?: 'day' | 'week'
}

export function getManagerSchedules() {
  return apiRequest<ManagerSchedule[]>('/api/manager/schedules')
}

/** Create/update payload for a shift — same shape the admin path uses. */
export interface ManagerScheduleInput {
  name: string
  shiftStart: string
  shiftEnd: string
  lateThresholdMinutes: number
  workDaysMask: number
  workCycleDays: number | null
  workCycleOnDays: number | null
  workCycleAnchor: string | null
  /** Left out = «unchanged» on the server, so an older form never flips a flexible shift back. */
  isFlexible?: boolean
  flexibleNormMinutes?: number | null
  flexibleNormPeriod?: 'day' | 'week'
}

export function createManagerSchedule(input: ManagerScheduleInput) {
  return apiRequest<{ id: string } | { error: string }>('/api/manager/schedules', { method: 'POST', body: input })
}

/** Refused (403 ScheduleUsedOutsideBranch) while anyone outside this manager's branches is on it —
 *  editing a shift re-judges past days for everyone on it. */
export function updateManagerSchedule(id: string, input: ManagerScheduleInput) {
  return apiRequest<{ id: string } | { error: string }>(`/api/manager/schedules/${id}`, { method: 'PUT', body: input })
}

export function deleteManagerSchedule(id: string) {
  return apiRequest<{ deleted: string } | { error: string }>(`/api/manager/schedules/${id}`, { method: 'DELETE' })
}
