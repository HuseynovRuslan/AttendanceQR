import { apiRequest } from './client'

/** Where an hourly leave («saatlıq icazə») stands — the backend's HourlyLeaveStatus. */
export type HourlyLeaveStatus = 'Pending' | 'Approved' | 'Rejected' | 'Cancelled' | 'Revoked'

/** One hourly leave as the screens are sent it (backend HourlyLeaveViews.View). Times are company-local "HH:mm". */
export interface HourlyLeave {
  id: string
  employeeId: string
  employeeName: string
  locationName: string | null
  date: string
  from: string
  to: string
  minutes: number
  isPaid: boolean
  reason: string
  status: HourlyLeaveStatus
  createdAtUtc: string
  /** Set when somebody else entered it (a manager), null when the employee asked themself. */
  requestedByName: string | null
  decidedByName: string | null
  decidedAtUtc: string | null
  decisionNote: string | null
  /** The caller's own leave: shown, never decided by them. */
  own: boolean
}

type Err = { error: string }

// ---- the employee -----------------------------------------------------------------------------------------------

/** GET /api/hourly-leaves/mine — the caller's own leaves, newest day first. */
export function getMyHourlyLeaves() {
  return apiRequest<HourlyLeave[] | Err>('/api/hourly-leaves/mine')
}

/** POST /api/hourly-leaves — ask for hours off. `clientRequestId` makes a retried submit one request. */
export function requestHourlyLeave(body: { date: string; from: string; to: string; reason: string; clientRequestId: string }) {
  return apiRequest<HourlyLeave | Err>('/api/hourly-leaves', { method: 'POST', body })
}

/** POST /api/hourly-leaves/{id}/cancel — withdraw one's own request before anybody decided it. */
export function cancelHourlyLeave(id: string) {
  return apiRequest<HourlyLeave | Err>(`/api/hourly-leaves/${id}/cancel`, { method: 'POST' })
}

// ---- the manager ------------------------------------------------------------------------------------------------

/** GET /api/admin/hourly-leaves — the leaves this person may see; pending first. */
export interface HourlyLeaveListParams {
  status?: HourlyLeaveStatus | 'all'
  from?: string
  to?: string
  locationId?: string
  structureId?: string
  /** A decision's pay kind — only granted (or granted, then revoked) leaves carry one. */
  paid?: boolean
  /** Part of a name, matched by the staff search's rule (SearchText). */
  q?: string
  /** Rows already shown: the server answers with the ones after them (see HOURLY_LEAVE_PAGE). */
  skip?: number
}

/** How many leaves one answer holds (the server's ListPage). A full page means there may be more. */
export const HOURLY_LEAVE_PAGE = 500

/** The server narrows within the caller's reach; an unset filter is left out of the query. */
export function getHourlyLeaves(params: HourlyLeaveListParams = {}) {
  const qs = new URLSearchParams()
  if (params.status) qs.set('status', params.status)
  if (params.from) qs.set('from', params.from)
  if (params.to) qs.set('to', params.to)
  if (params.locationId) qs.set('locationId', params.locationId)
  if (params.structureId) qs.set('structureId', params.structureId)
  if (params.paid !== undefined) qs.set('paid', String(params.paid))
  if (params.q) qs.set('q', params.q)
  if (params.skip) qs.set('skip', String(params.skip))
  const q = qs.toString()
  return apiRequest<HourlyLeave[] | Err>(`/api/admin/hourly-leaves${q ? `?${q}` : ''}`)
}

/** GET /api/admin/hourly-leaves/pending-count — the menu's badge. */
export function getHourlyLeavePendingCount() {
  return apiRequest<{ count: number } | Err>('/api/admin/hourly-leaves/pending-count')
}

/** The figures above the list, within the caller's reach — never narrowed by the list's filters. */
export interface HourlyLeaveSummary {
  /** Company date the figures are for, "YYYY-MM-DD". */
  date: string
  /** Requests waiting on this person — the badge's count (one's own is not theirs to decide). */
  pending: number
  /** Leaves granted today, whatever day they are for. */
  approvedToday: number
  /** Granted leaves for today's date, and their length. */
  todayCount: number
  todayMinutes: number
}

/** GET /api/admin/hourly-leaves/summary */
export function getHourlyLeaveSummary() {
  return apiRequest<HourlyLeaveSummary | Err>('/api/admin/hourly-leaves/summary')
}

/** POST /api/admin/hourly-leaves — enter one directly; granted at once. */
export function createHourlyLeave(body: { employeeId: string; date: string; from: string; to: string; reason: string; isPaid: boolean }) {
  return apiRequest<HourlyLeave | Err>('/api/admin/hourly-leaves', { method: 'POST', body })
}

export function approveHourlyLeave(id: string, isPaid: boolean, note?: string) {
  return apiRequest<HourlyLeave | Err>(`/api/admin/hourly-leaves/${id}/approve`, { method: 'POST', body: { isPaid, note: note || null } })
}

export function rejectHourlyLeave(id: string, note: string) {
  return apiRequest<HourlyLeave | Err>(`/api/admin/hourly-leaves/${id}/reject`, { method: 'POST', body: { note } })
}

export function revokeHourlyLeave(id: string, note: string) {
  return apiRequest<HourlyLeave | Err>(`/api/admin/hourly-leaves/${id}/revoke`, { method: 'POST', body: { note } })
}
