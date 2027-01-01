import { addDays, minutesAgo, TODAY } from '../clock.mjs'
import { roleLabels } from '../data/access.mjs'
import { FEATURES } from '../data/company.mjs'
import { guid } from '../data/random.mjs'
import * as reports from '../data/reports.mjs'
import { reply } from '../http.mjs'

/** The signed-in person: rights, profile, own days, push. The employee screens live on these. */

const place = (w) => { const l = w.locations.find((x) => x.id === w.me.locationId); return l ? { id: l.id, name: l.name, latitude: l.latitude, longitude: l.longitude, radiusMeters: l.radiusMeters } : null }
const mine = (w, back) => (w.active.length ? reports.records(w.attendance, w.me, addDays(TODAY, -back), TODAY).map((r) => ({ ...r, mayScanAgain: true, carriedOver: false })) : [])

export const meRoutes = {
  'GET /api/me/access': (w) => w.access,
  'GET /api/me/role-labels': (w) => roleLabels(w.roleRows),
  'GET /api/attendance/me/profile': (w) => {
    const l = w.locations.find((x) => x.id === w.me.locationId)
    const hours = w.active.length ? w.attendance.scheduleOn(w.me, TODAY) : null
    return {
      fullName: w.me.fullName, email: null, role: w.me.role, position: w.me.position, locationName: l?.name ?? null, locationId: l?.id, requireGeofence: l?.requireGeofence ?? true, birthDate: w.me.birthDate,
      photoRequired: true, canFieldCheckIn: false, qrlessCheckIn: false, canShareDevice: false, hasAvatar: false, avatarUpdatedAtUtc: null, consentRequired: false, unverifiedCheckIns: 0, lastCheckInUnverified: false,
      shiftStart: hours?.start ?? null, shiftEnd: hours?.end ?? null, isFlexible: hours?.flexible ?? false, features: FEATURES,
    }
  },
  'GET /api/attendance/me': (w) => mine(w, 45),
  'GET /api/attendance/me/today': (w) => mine(w, 0)[0] ?? reply(204, undefined),
  'GET /api/attendance/me/device': (w) => ({ bound: true, revoked: false, deviceLabel: 'Android · Chrome', boundAtUtc: w.me.createdAtUtc, activeDeviceCount: 1, autoBindEnabled: true, location: place(w), locations: place(w) ? [place(w)] : [] }),
  'GET /api/attendance/me/avatar': () => reply(404, { error: 'NoAvatar' }),
  'GET /api/attendance/missed-checkout': () => ({ openDay: null, monthlyCount: 0, limit: 3, pending: false }),
  'POST /api/attendance/me/consent': () => ({ acceptedAtUtc: minutesAgo(0) }),
  'POST /api/attendance/reason': () => ({ ok: true }),
  'POST /api/attendance/scan-failure': () => reply(204, undefined),
  'GET /api/hourly-leaves/mine': (w) => w.hourly.filter((h) => h.employeeId === w.me.id),
  'GET /api/site-visits/mine': (w) => w.sites.filter((v) => v.employeeId === w.me.id),
  'GET /api/presence-checks/pending': () => ({ check: null }),
  'GET /api/vote/status': () => ({ enabled: false, isOpen: false, opensOn: null, closesOn: null, opensAt: null, closesAt: null, hasVoted: false, canVote: false, tooFewColleagues: false, locationName: null, period: `${TODAY.slice(0, 7)}-01`, candidates: [] }),
  'GET /api/vote/my-awards': () => [],

  'GET /api/push/public-key': () => ({ enabled: false, publicKey: '' }),
  'GET /api/push/inbox': () => [{ id: guid('inbox:1'), type: 'CheckOutSoon', title: 'Çıxışı unutmayın', body: 'Növbəniz 15 dəqiqəyə bitir.', createdAtUtc: minutesAgo(1000) }],
  'GET /api/push/pending-warning': () => null,
  'POST /api/push/subscribe': () => ({ ok: true }),
  'POST /api/push/unsubscribe': () => ({ ok: true }),
  'POST /api/push/register-native': () => ({ ok: true }),
  'POST /api/push/unregister-native': () => ({ ok: true }),
  'POST /api/push/test': () => ({ reached: 0, transient: false }),
  'POST /api/telemetry/error': () => reply(204, undefined),
  'POST /api/telemetry/scan': () => reply(204, undefined),
}
