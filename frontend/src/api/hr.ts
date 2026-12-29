import { apiRequest } from './client'

/**
 * The HR card and the HR list (HR Faza 1A) — AdminHrController. Behind the company's «hr_leave» switch (off until the
 * platform operator turns it on: every call is then 403 «FeatureDisabled») and the company administrator's alone: a
 * branch manager is refused.
 *
 * What the card says is worked out on the server from the hire and leaving dates, in the company's calendar: the time
 * at the company and the work year. Prior service is entered by hand from a document. The two are never added together
 * here: the time at the company is calendar time, for information — not the service a leave is counted from.
 */

/** Years, months and days — both days counted (hired today: 0 / 0 / 1). */
export interface ServiceSpan {
  years: number
  months: number
  days: number
}

/** Where a prior service figure came from. */
export type PriorServiceSource = 'WorkBook' | 'Emas' | 'OtherDocument'

export interface PriorService extends ServiceSpan {
  source: PriorServiceSource
}

export interface HrWorkYear {
  /** 1 for the first year from the hire date. */
  number: number
  start: string
  end: string
  /** The year is cut short by the leaving date. */
  endsAtTermination: boolean
}

/**
 * NoHireDate — no hire date, nothing computed; NotStarted — the hire date is still ahead; Working; Left — the leaving
 * date has passed (the time stops on it); DatesInconsistent — a leaving date before the hire date.
 *
 * Never read from the account: a switched-off account is not a person who left.
 */
export type EmploymentState = 'NoHireDate' | 'NotStarted' | 'Working' | 'Left' | 'DatesInconsistent'

/** What HR still has to fill in: no hire date, dates that contradict each other, prior service not known. */
export type HrGap = 'HireDate' | 'Dates' | 'PriorService'

export interface HrCard {
  employeeId: string
  /** False for a panel-only account: not HR's, nothing below is filled. */
  tracked: boolean
  panelOnly: boolean
  isActive: boolean
  /** The card of the person looking at it — nobody edits their own. */
  isSelf: boolean
  canEdit: boolean
  state: EmploymentState | null
  timeAtCompany: ServiceSpan | null
  workYear: HrWorkYear | null
  /** Null — not known (which is not zero: zero is 0/0/0 with its document). */
  priorService: PriorService | null
  confirmedByName: string | null
  confirmedAtUtc: string | null
  gaps: HrGap[]
  /** The card's version as read — sent back with a change, so a card saved by somebody else since is not overwritten. */
  version: number
  /** The company's today the card was counted on. */
  asOf: string
}

export interface HrListRow {
  id: string
  fullName: string
  position: string | null
  locationId: string
  locationName: string | null
  isActive: boolean
  hireDate: string | null
  terminationDate: string | null
  state: EmploymentState
  timeAtCompany: ServiceSpan | null
  workYear: HrWorkYear | null
  priorService: PriorService | null
  gaps: HrGap[]
}

export interface HrList {
  items: HrListRow[]
  total: number
  page: number
  pageSize: number
  /** The same list under each gap filter — the filter's count before it is pressed. */
  counts: { all: number; noHireDate: number; incomplete: number }
  asOf: string
}

/** «active» (the default), «inactive», «all» — about the ACCOUNT, never about leaving. */
export type HrStatusFilter = 'active' | 'inactive' | 'all'
export type HrGapFilter = 'noHireDate' | 'incomplete'

export interface HrListQuery {
  search?: string
  locationId?: string
  status?: HrStatusFilter
  gap?: HrGapFilter
  page?: number
  pageSize?: number
}

export interface HrError {
  error: string
  version?: number
  max?: number
  maxYears?: number
  feature?: string
}

/** The longest reason the server accepts for a change on the card (HrProfileAudit.MaxReasonLength). */
export const HR_REASON_MAX = 300
/** The most years of prior service the card takes (AdminHrController.MaxPriorYears). */
export const PRIOR_YEARS_MAX = 60

export function hrListQueryString(query: HrListQuery): string {
  const q = new URLSearchParams()
  if (query.search?.trim()) q.set('search', query.search.trim())
  if (query.locationId) q.set('locationId', query.locationId)
  if (query.status && query.status !== 'active') q.set('status', query.status)
  if (query.gap) q.set('gap', query.gap)
  if (query.page && query.page > 1) q.set('page', String(query.page))
  if (query.pageSize) q.set('pageSize', String(query.pageSize))
  return q.toString()
}

/** GET /api/admin/hr/employees — the HR list, filtered and paged by the server. */
export function getHrList(query: HrListQuery = {}) {
  const qs = hrListQueryString(query)
  return apiRequest<HrList | HrError>(`/api/admin/hr/employees${qs ? `?${qs}` : ''}`)
}

/** GET /api/admin/hr/employees/{id} — a person's HR card. */
export function getHrCard(employeeId: string) {
  return apiRequest<HrCard | HrError>(`/api/admin/hr/employees/${employeeId}`)
}

/**
 * PUT /api/admin/hr/employees/{id}/prior-service — sets, changes or clears (null) the prior service. A change needs a
 * reason (at most {@link HR_REASON_MAX}); saving the same value again needs none and writes nothing. Errors:
 * PriorServiceOutOfRange, PriorServiceSourceInvalid, ReasonRequired, ReasonTooLong, VersionConflict (409, with the
 * current version), OwnHrProfile (403), PanelOnlyAccount, EmployeeNotFound.
 */
export function setPriorService(employeeId: string, priorService: PriorService | null, reason: string, version: number) {
  return apiRequest<HrCard | HrError>(`/api/admin/hr/employees/${employeeId}/prior-service`, {
    method: 'PUT',
    body: { priorService, reason, version },
  })
}

/** One recorded change of somebody's prior service, newest first. */
export interface HrHistoryItem {
  atUtc: string
  byName: string | null
  /** Made by the platform's support inside a support session. */
  bySupport: boolean
  from: PriorService | null
  to: PriorService | null
  reason: string
}

/** GET /api/admin/hr/employees/{id}/history — every change of the card, newest first. */
export function getHrHistory(employeeId: string) {
  return apiRequest<HrHistoryItem[] | HrError>(`/api/admin/hr/employees/${employeeId}/history`)
}
