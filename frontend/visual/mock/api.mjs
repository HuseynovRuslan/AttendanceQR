import { NOW_MS } from './clock.mjs'
import { selfie } from './data/pictures.mjs'
import { attendanceRoutes } from './routes/attendance.mjs'
import { companyRoutes } from './routes/company.mjs'
import { meRoutes } from './routes/me.mjs'
import { peopleRoutes } from './routes/people.mjs'
import { requestRoutes } from './routes/requests.mjs'
import { buildWorld } from './world.mjs'

/**
 * The whole API, answered from memory.
 *
 *   const api = createMockApi({ role: 'admin', scenario: 'normal', size: 'normal' })
 *   api.handle({ method: 'GET', url: 'http://localhost:5103/api/reports/today' })  →  { status, json | body, delayMs }
 *
 * An address nobody wrote an answer for gets 404 {"error":"no mock: …"} and lands in `api.missing` — never an empty
 * list, which would look like a page that works.
 */

export const ROLES = ['admin', 'manager', 'restricted', 'employee']
export const SCENARIOS = ['normal', 'empty', 'large', 'error', 'slow', 'offline', 'offline-save']

/** Asked before a page can even open: these keep working in the `error` scenario and stay quick in `slow`. */
const ALWAYS_FINE = new Set(['/api/me/access', '/api/tenant/branding', '/api/me/role-labels', '/api/attendance/me/profile', '/api/push/public-key'])
const SLOW_MS = 2500

/** 'GET /api/a/:id' → its method and a pattern; fixed words are tried before `:names`. */
export const table = Object.entries({ ...meRoutes, ...companyRoutes, ...peopleRoutes, ...attendanceRoutes, ...requestRoutes }).map(([key, handler]) => {
  const [method, path] = key.split(' ')
  const names = []
  const pattern = new RegExp(`^${path.replace(/:(\w+)/g, (_, name) => { names.push(name); return '([^/]+)' })}$`)
  return { method, pattern, names, handler, path }
}).sort((a, b) => a.names.length - b.names.length)

export function createMockApi({ role = 'admin', scenario = 'normal', size } = {}) {
  if (!ROLES.includes(role)) throw new Error(`Unknown role «${role}». One of: ${ROLES.join(', ')}`)
  if (!SCENARIOS.includes(scenario)) throw new Error(`Unknown scenario «${scenario}». One of: ${SCENARIOS.join(', ')}`)
  const world = buildWorld({ role, scenario, size: size ?? (scenario === 'large' ? 'large' : 'normal') })
  const missing = new Set()

  function handle({ method, url, body = null }) {
    const { pathname, searchParams } = new URL(url, 'http://localhost:5103')
    if (pathname.startsWith('/mock-photo/')) return { status: 200, body: selfie(decodeURIComponent(pathname.slice(12))), contentType: 'image/svg+xml', delayMs: 0 }
    // The live connection is refused on purpose, so it is not a gap in the mock.
    if (pathname.startsWith('/hubs/')) return { status: 403, json: null, delayMs: 0 }

    const delayMs = scenario === 'slow' && !ALWAYS_FINE.has(pathname) ? SLOW_MS : 0
    const route = table.find((r) => r.method === method && r.pattern.test(pathname))
    if (!route) {
      missing.add(`${method} ${pathname}`)
      return { status: 404, json: { error: `no mock: ${method} ${pathname}` }, delayMs: 0 }
    }
    // The connection is gone: no answer at all, which the app sees as an exception and not as a status.
    if (!ALWAYS_FINE.has(pathname) && (scenario === 'offline' || (scenario === 'offline-save' && method !== 'GET'))) return { drop: true }
    if (scenario === 'error' && method === 'GET' && !ALWAYS_FINE.has(pathname)) return { status: 500, json: { error: 'ServerError' }, delayMs: 0 }

    const values = pathname.match(route.pattern).slice(1).map(decodeURIComponent)
    const params = Object.fromEntries(route.names.map((name, i) => [name, values[i]]))
    const answer = route.handler(world, { params, query: searchParams, body })
    if (answer?.__reply) return { status: answer.status, json: answer.json, body: answer.body, contentType: answer.contentType, delayMs }
    return { status: 200, json: answer, delayMs }
  }

  return { handle, missing, world, nowMs: NOW_MS }
}
