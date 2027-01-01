import { spawn } from 'node:child_process'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { chromium } from 'playwright'
import { createMockApi } from './mock/api.mjs'
import { NOW_MS } from './mock/clock.mjs'
import { MAP_TILE } from './mock/data/pictures.mjs'

/** Starts the real app and opens it in a browser whose whole network is this folder. */

const FRONTEND = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..')
export const OUT = path.join(FRONTEND, 'visual', 'out')
// The server listens on 127.0.0.1 only (vite.config.ts would open it to the whole network). The browser still says
// «localhost»: BrandingContext reads the company out of the host name, and «127» is not one.
export const APP = 'http://localhost:5317'
const API = 'http://localhost:5103'
const TILES = /^https:\/\/([a-z0-9-]+\.)*(tile\.openstreetmap\.org|basemaps\.cartocdn\.com)\//

export const SIZES = {
  desktop: { viewport: { width: 1366, height: 768 } },
  wide: { viewport: { width: 1920, height: 1080 } },
  tablet: { viewport: { width: 820, height: 1180 }, hasTouch: true },
  /** A real window, as large as the screen: only for open.mjs. */
  window: { viewport: null },
  phone: { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true, deviceScaleFactor: 2 },
}

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms))

// ── the dev server ───────────────────────────────────────────────────────────────────────────────────────────

const answers = async () => { try { return (await fetch(`${APP}/`)).ok } catch { return false } }

/** Uses the server that is already on 5317, or starts one. Returns `stop()`, which ends only a server started here. */
export async function startServer() {
  if (await answers()) return { stop: () => {}, reused: true }
  let output = ''
  const child = spawn(process.execPath, [path.join(FRONTEND, 'node_modules', 'vite', 'bin', 'vite.js'), '--host', '127.0.0.1', '--port', '5317', '--strictPort'], {
    cwd: FRONTEND, env: { ...process.env, VITE_API_URL: API }, stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true,
  })
  for (const stream of [child.stdout, child.stderr]) stream.on('data', (d) => { output = (output + d).slice(-4000) })
  const stop = () => { child.kill() }
  process.once('exit', stop)
  for (let i = 0; i < 240; i++) {
    if (child.exitCode !== null) throw new Error(`Vite did not start:\n${output}`)
    if (await answers()) return { stop, reused: false }
    await sleep(250)
  }
  stop()
  throw new Error(`Vite did not answer on ${APP} within a minute:\n${output}`)
}

export const launch = ({ headed = false } = {}) => chromium.launch({ headless: !headed, args: ['--deny-permission-prompts', '--font-render-hinting=none', ...(headed ? ['--start-maximized'] : [])] })

// ── one page, signed in, on the mocked API ───────────────────────────────────────────────────────────────────

/** An unsigned token: the app only reads its middle part, and nothing here checks a signature. ASCII only — atob. */
function sampleToken(world) {
  const part = (o) => Buffer.from(JSON.stringify(o)).toString('base64url')
  const role = { admin: 'Admin', manager: 'Manager' }[world.role] ?? 'Employee'
  return `${part({ alg: 'none', typ: 'JWT' })}.${part({ sub: world.me.id, email: 'admin@example.com', role, exp: Math.round(NOW_MS / 1000) + 400 * 86_400, tv: '0' })}.numune`
}

/**
 * Opens a browser context for one role, scenario, theme and language. `viewport` is a name from SIZES; `size` is how
 * much data there is ('normal' | 'large'). `ticking` lets the clock run and keeps motion (open.mjs); pictures freeze both.
 */
export async function openPanel({ browser, role = 'admin', scenario = 'normal', size, theme = 'light', lang = 'az', locale = 'az-AZ', viewport = 'desktop', headed = false, signedIn = true, ticking = false } = {}) {
  const own = browser ? null : await launch({ headed })
  const api = createMockApi({ role, scenario, size })
  const context = await (browser ?? own).newContext({
    ...SIZES[viewport], locale, timezoneId: 'Asia/Baku', serviceWorkers: 'block', reducedMotion: ticking ? 'no-preference' : 'reduce', colorScheme: theme === 'dark' ? 'dark' : 'light',
  })
  const log = { consoleErrors: [], pageErrors: [], blocked: new Set(), refused: new Set() }
  // Everything on its way: the API answers and the app's own modules (a screen that is still loading its code is blank
  // and perfectly quiet towards the API).
  const onTheWay = new Set()
  let lastRequest = Date.now()
  // The `slow` scenario: answers wait here until finish() is called, so its pictures always show the loading state,
  // however fast the machine is. In the live window they simply take their 2.5 seconds.
  const held = new Set()
  let letGo
  const gate = new Promise((resolve) => { letGo = resolve })

  await context.route('**/*', async (route) => {
    const request = route.request()
    const url = request.url()
    if (url.startsWith(`${APP}/`)) {
      // The app calls its own address only when the server was started without VITE_API_URL.
      if (new URL(url).pathname.startsWith('/api/') && request.resourceType() === 'fetch') log.pageErrors.push(`The server on 5317 was started without VITE_API_URL=${API}: stop it and run again (${url})`)
      return route.continue()
    }
    if (TILES.test(url)) return route.fulfill({ status: 200, contentType: 'image/png', body: MAP_TILE, headers: { 'access-control-allow-origin': '*' } })
    if (!url.startsWith(`${API}/`)) { log.blocked.add(new URL(url).host); return route.abort() }

    const cors = { 'access-control-allow-origin': '*', 'access-control-allow-headers': '*, authorization, content-type, idempotency-key', 'access-control-allow-methods': '*, PUT, DELETE' }
    if (request.method() === 'OPTIONS') return route.fulfill({ status: 204, headers: cors })
    try {
      let body = null
      try { body = request.postDataJSON() } catch { /* a file upload */ }
      const answer = api.handle({ method: request.method(), url, body })
      if (answer.drop) return await route.abort('internetdisconnected')
      if (answer.status >= 400) log.refused.add(`${answer.status} ${request.method()} ${new URL(url).pathname}`)
      if (answer.delayMs) {
        held.add(request)
        await (ticking ? sleep(answer.delayMs) : gate)
        held.delete(request)
      }
      await route.fulfill({
        status: answer.status, headers: cors, contentType: answer.contentType ?? 'application/json; charset=utf-8',
        body: answer.body ?? (answer.json === undefined || answer.status === 204 ? '' : JSON.stringify(answer.json)),
      })
    } catch (e) {
      // The page went away while its answer was on the way: not a fault. Anything else is a bug in the mock.
      if (!/closed|disposed|already handled/i.test(String(e))) log.pageErrors.push(`mock: ${request.method()} ${url}: ${e.stack ?? e}`)
    }
  })
  await context.routeWebSocket((url) => url.host !== new URL(APP).host, (ws) => ws.close())

  await context.addInitScript(({ token, prefs, profile }) => {
    try {
      if (token) localStorage.setItem('attendanceqr.jwt', token)
      if (profile) localStorage.setItem('attendanceqr.profiles', JSON.stringify([profile]))
      localStorage.setItem('qrlog.panel.prefs', JSON.stringify(prefs))
      // «Yüngül rejim» switches effects off on weak machines; pictures must not depend on the machine.
      localStorage.setItem('attendanceqr.lite', '0')
    } catch { /* about:blank has no storage */ }
  }, {
    token: signedIn ? sampleToken(api.world) : null, prefs: { v: 1, people: { [api.world.me.id]: { theme, lang } } },
    profile: signedIn && role === 'employee' ? { employeeId: api.world.me.id, name: api.world.me.fullName, token: sampleToken(api.world), addedAtMs: NOW_MS - 86_400_000 } : null,
  })

  const page = await context.newPage()
  if (ticking) { await page.clock.install({ time: NOW_MS }); await page.clock.resume() } else await page.clock.setFixedTime(NOW_MS)
  page.on('request', (r) => { onTheWay.add(r); lastRequest = Date.now() })
  for (const end of ['requestfinished', 'requestfailed']) page.on(end, (r) => { onTheWay.delete(r); lastRequest = Date.now() })
  // A reload drops the old document's requests without telling.
  page.on('framenavigated', (f) => { if (f === page.mainFrame()) { onTheWay.clear(); lastRequest = Date.now() } })
  page.on('pageerror', (e) => log.pageErrors.push(e.stack ?? String(e)))
  page.on('console', (m) => {
    if (m.type() !== 'error') return
    // The browser's own line for every 4xx and blocked address; those are listed on their own, with their paths.
    if (m.text().startsWith('Failed to load resource')) return
    // The live connection is refused on purpose (see /api/notifications/stream-ticket).
    if (m.text().includes('stream-ticket 403')) return
    log.consoleErrors.push(m.text().slice(0, 600))
  })

  const quiet = (ms) => [...onTheWay].every((r) => held.has(r)) && Date.now() - lastRequest >= ms

  /** Waits until nothing is on its way, something is drawn, the fonts are in and two frames have passed. Survives a reload. */
  async function settle({ quietMs = 350, timeoutMs = 30_000 } = {}) {
    const end = Date.now() + timeoutMs
    while (Date.now() < end) {
      if (quiet(quietMs)) {
        try {
          const drawn = await page.evaluate(async () => {
            await document.fonts.ready
            await Promise.all([...document.images].filter((i) => !i.complete && i.loading !== 'lazy').map((i) => new Promise((done) => { i.onload = i.onerror = done; setTimeout(done, 2000) })))
            await new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done)))
            return document.getElementById('root')?.innerText.trim() !== ''
          })
          if (drawn && quiet(quietMs)) return true
        } catch { /* navigated under us: wait again */ }
      }
      await sleep(60)
    }
    return false
  }

  /** Opens a screen from pages.mjs and waits for it. */
  async function visit(target) {
    const where = typeof target === 'string' ? target : target.path(api.world)
    lastRequest = Date.now()
    await page.goto(`${APP}${where}`, { waitUntil: 'load' })
    let ready = await settle()
    if (ready && target.waitUntilGone && scenario !== 'slow') {
      await page.waitForFunction((words) => !document.body.innerText.includes(words), target.waitUntilGone, { timeout: 15_000 })
      ready = await settle()
    }
    if (!ready) log.pageErrors.push(`Blank or still loading after 30 s (${onTheWay.size} requests on their way)`)
    return where
  }
  /** `slow` only: lets the held answers go and waits for the finished screen. */
  async function finish() {
    letGo()
    if (!(await settle())) log.pageErrors.push(`Still loading 30 s after the slow answers came (${onTheWay.size} requests on their way)`)
  }
  const crashed = () => page.evaluate(() => document.body.innerText.includes('Ekranda xəta baş verdi'))

  return { page, context, api, log, visit, settle, finish, crashed, close: async () => { letGo(); await context.close(); await own?.close() } }
}

// ── small things the command-line tools share ────────────────────────────────────────────────────────────────

/** `--name value` and `--flag`; an unknown name stops the run instead of being ignored. */
export function readArgs(argv, defaults) {
  const args = { ...defaults }
  for (let i = 0; i < argv.length; i++) {
    const name = argv[i].replace(/^--/, '')
    if (!argv[i].startsWith('--') || !(name in defaults)) throw new Error(`Unknown option «${argv[i]}». Known: ${Object.keys(defaults).map((k) => `--${k}`).join(' ')}`)
    args[name] = typeof defaults[name] === 'boolean' ? true : argv[++i]
  }
  return args
}

/** Runs `work` over the list, `count` at a time, and keeps the answers in the list's order. */
export async function inParallel(list, count, work) {
  const results = []
  let next = 0
  await Promise.all(Array.from({ length: Math.min(count, list.length) }, async () => {
    while (next < list.length) { const i = next++; results[i] = await work(list[i]) }
  }))
  return results
}

/** The first visit after a start makes Vite prepare the libraries, and it may reload the page: spend that on a page nobody keeps. */
export async function warmUp(browser) {
  for (const target of ['/admin/dashboard', '/admin/problems']) {
    const p = await openPanel({ browser })
    try { await p.visit(target) } finally { await p.close() }
  }
}
