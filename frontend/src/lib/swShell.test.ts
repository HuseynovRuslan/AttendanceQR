import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { runInNewContext } from 'node:vm'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * The service worker's app shell, run as the browser runs it (public/sw.js is a classic script): what opening the app
 * gets on a slow line, on no line, after a deploy — and what stays on the phone (audit 03.12.2026, P2-10 and P2-15).
 *
 * A Cache Storage stand-in keyed by URL, a network that answers each URL as the test says, and the events the browser
 * would send. Nothing of the worker is copied here: the file itself runs.
 */
const ORIGIN = 'https://app.test'
const abs = (u: string) => new URL(u, ORIGIN).href
const shellHtml = (build: string) =>
  `<!doctype html><script type="module" src="/assets/index-${build}.js"></script><link rel="stylesheet" href="/assets/index-${build}.css">`

type Answer = { status?: number; body?: string; afterMs?: number; fail?: boolean }

class FakeCache {
  entries = new Map<string, Response>()
  private key(req: string | Request) { return typeof req === 'string' ? abs(req) : req.url }
  async match(req: string | Request) { return this.entries.get(this.key(req))?.clone() }
  async put(req: string | Request, res: Response) { this.entries.set(this.key(req), res) }
  async add(req: string) {
    const res = await world.fetch(abs(req))
    if (!res.ok) throw new Error('bad status')
    this.entries.set(abs(req), res)
  }
  async delete(req: string | Request) { return this.entries.delete(this.key(req)) }
}

const world = {
  answers: new Map<string, Answer>(),
  fetched: [] as string[],
  fetch: async (input: string | Request): Promise<Response> => {
    const url = typeof input === 'string' ? abs(input) : input.url
    world.fetched.push(url)
    const a = world.answers.get(url) ?? { status: 404, body: '' }
    if (a.afterMs) await new Promise((r) => setTimeout(r, a.afterMs))
    if (a.fail) throw new TypeError('Failed to fetch')
    return new Response(a.body ?? '', { status: a.status ?? 200 })
  },
}

let cache: FakeCache
let handlers: Record<string, (e: unknown) => void>

function boot() {
  handlers = {}
  cache = new FakeCache()
  const caches = {
    open: async () => cache,
    match: async (req: string | Request) => cache.match(req),
    keys: async () => ['qrlog-shell-v6'],
    delete: async () => true,
  }
  const self = {
    addEventListener: (type: string, fn: (e: unknown) => void) => { handlers[type] = fn },
    location: { origin: ORIGIN },
    clients: { claim: () => Promise.resolve() },
    skipWaiting: () => {},
    registration: { showNotification: () => Promise.resolve() },
  }
  const code = readFileSync(fileURLToPath(new URL('../../public/sw.js', import.meta.url)), 'utf8')
  runInNewContext(code, {
    self, caches, URL, Response, Promise, Set, JSON,
    fetch: (input: string | Request, _init?: unknown) => world.fetch(input),
    setTimeout, clearTimeout,
  })
}

/** Send an event; returns what respondWith got and everything waitUntil was handed. */
function dispatch(type: 'install' | 'fetch', request?: { url: string; method: string; mode: string }) {
  let responded: Promise<Response> | undefined
  const waits: Promise<unknown>[] = []
  handlers[type]({
    request,
    respondWith: (p: Promise<Response>) => { responded = p },
    waitUntil: (p: Promise<unknown>) => { waits.push(p) },
  })
  return { responded, settled: async () => { for (let i = 0; i < waits.length; i++) await waits[i] } }
}

const navigate = () => dispatch('fetch', { url: abs('/'), method: 'GET', mode: 'navigate' })
const cachedUrls = () => [...cache.entries.keys()].map((u) => u.replace(ORIGIN, '')).sort()

beforeEach(() => {
  vi.useFakeTimers()
  world.answers.clear()
  world.fetched = []
  boot()
})
afterEach(() => vi.useRealTimers())

describe('installing the worker', () => {
  it('keeps the shell AND the files it names — so the next opening works with no signal (P2-15)', async () => {
    world.answers.set(abs('/index.html'), { body: shellHtml('A') })
    world.answers.set(abs('/assets/index-A.js'), { body: 'js' })
    world.answers.set(abs('/assets/index-A.css'), { body: 'css' })

    const install = dispatch('install')
    await install.settled()

    expect(cachedUrls()).toEqual(['/__stale-assets.json', '/assets/index-A.css', '/assets/index-A.js', '/index.html'])
  })
})

describe('opening the app', () => {
  async function installed(build: string) {
    world.answers.set(abs('/index.html'), { body: shellHtml(build) })
    world.answers.set(abs(`/assets/index-${build}.js`), { body: 'js' })
    world.answers.set(abs(`/assets/index-${build}.css`), { body: 'css' })
    await dispatch('install').settled()
  }

  it('on a slow line opens the phone’s shell after 3 s, and keeps the network’s page for next time (P2-10)', async () => {
    await installed('A')
    world.answers.set(abs('/'), { body: shellHtml('B'), afterMs: 20_000 })
    world.answers.set(abs('/assets/index-B.js'), { body: 'js' })
    world.answers.set(abs('/assets/index-B.css'), { body: 'css' })

    const open = navigate()
    let page: Response | undefined
    void open.responded!.then((r) => { page = r })
    await vi.advanceTimersByTimeAsync(2_900)
    expect(page).toBeUndefined()
    await vi.advanceTimersByTimeAsync(200)
    expect(await page!.text()).toBe(shellHtml('A'))

    // The network's page arrives later and becomes the shell, with its files — the old ones stay: the page opened
    // from build A is loading them right now.
    await vi.advanceTimersByTimeAsync(20_000)
    await open.settled()
    expect(await (await cache.match('/index.html'))!.text()).toBe(shellHtml('B'))
    expect(cachedUrls()).toEqual(expect.arrayContaining(['/assets/index-A.js', '/assets/index-B.js', '/assets/index-B.css']))
  })

  it('after a deploy, opened from the network, lets go of the old build’s files (P2-10)', async () => {
    await installed('A')
    world.answers.set(abs('/'), { body: shellHtml('B') })

    const open = navigate()
    expect(await (await open.responded!).text()).toBe(shellHtml('B'))
    await open.settled()

    expect(cachedUrls()).not.toContain('/assets/index-A.js')
    expect(cachedUrls()).not.toContain('/assets/index-A.css')
    expect(await (await cache.match('/index.html'))!.text()).toBe(shellHtml('B'))
  })

  it('lets go of a build it could not let go of earlier, when it opened from the phone', async () => {
    await installed('A')
    // A slow opening: B becomes the shell while the page loads A.
    world.answers.set(abs('/'), { body: shellHtml('B'), afterMs: 10_000 })
    world.answers.set(abs('/assets/index-B.js'), { body: 'js' })
    world.answers.set(abs('/assets/index-B.css'), { body: 'css' })
    const slow = navigate()
    await vi.advanceTimersByTimeAsync(11_000)
    await slow.settled()
    expect(cachedUrls()).toContain('/assets/index-A.js')

    // The next opening is quick, and shows build B.
    world.answers.set(abs('/'), { body: shellHtml('B') })
    const quick = navigate()
    await quick.responded
    await quick.settled()

    expect(cachedUrls()).not.toContain('/assets/index-A.js')
    expect(cachedUrls()).toContain('/assets/index-B.js')
  })

  it('with no line at all opens the phone’s shell', async () => {
    await installed('A')
    world.answers.set(abs('/'), { fail: true })

    expect(await (await navigate().responded!).text()).toBe(shellHtml('A'))
  })

  it('during a deploy window (502) opens the phone’s shell, not the error page', async () => {
    await installed('A')
    world.answers.set(abs('/'), { status: 502, body: 'Bad Gateway' })

    expect(await (await navigate().responded!).text()).toBe(shellHtml('A'))
  })

  it('with nothing on the phone waits for the network, however slow', async () => {
    world.answers.set(abs('/'), { body: shellHtml('A'), afterMs: 10_000 })

    const open = navigate()
    let page: Response | undefined
    void open.responded!.then((r) => { page = r })
    await vi.advanceTimersByTimeAsync(5_000)
    expect(page).toBeUndefined()
    await vi.advanceTimersByTimeAsync(5_100)
    expect(await page!.text()).toBe(shellHtml('A'))
  })
})

describe('the files a page loads only later — the scanner, the field screen (Faza 1.1, N3)', () => {
  // The build names them in a meta tag the browser ignores (vite.config.ts). The shell does not load them, so they were
  // never kept: the scanner or /field opened on a weak line asked the network — «Importing a module script failed».
  const shellWithLater = (build: string) =>
    `${shellHtml(build)}<meta name="qrlog-offline" content="/assets/scanner-${build}.js /assets/FieldVisitsPage-${build}.js">`
  const serve = (build: string, afterMs = 0) => {
    world.answers.set(abs('/index.html'), { body: shellWithLater(build) })
    world.answers.set(abs('/'), { body: shellWithLater(build), afterMs })
    for (const f of [`index-${build}.js`, `index-${build}.css`, `scanner-${build}.js`, `FieldVisitsPage-${build}.js`])
      world.answers.set(abs(`/assets/${f}`), { body: f })
  }

  it('installing keeps them with the shell — the first opening with no signal has the scanner', async () => {
    serve('A')
    await dispatch('install').settled()

    expect(cachedUrls()).toEqual(expect.arrayContaining(['/assets/scanner-A.js', '/assets/FieldVisitsPage-A.js']))
  })

  it('a new build opened from the network keeps them — after the page has had the line to itself', async () => {
    serve('A')
    await dispatch('install').settled()
    serve('B')

    const open = navigate()
    await open.responded
    await vi.advanceTimersByTimeAsync(1_000)
    // Not yet: the page shown is downloading its own entry on this line.
    expect(world.fetched.filter((u) => u.endsWith('/assets/scanner-B.js'))).toHaveLength(0)
    await vi.advanceTimersByTimeAsync(5_000)
    await open.settled()

    expect(cachedUrls()).toEqual(expect.arrayContaining(['/assets/scanner-B.js', '/assets/FieldVisitsPage-B.js']))
    // And the previous build's are let go of with the rest of it.
    expect(cachedUrls()).not.toContain('/assets/scanner-A.js')
    expect(cachedUrls()).not.toContain('/assets/FieldVisitsPage-A.js')
  })

  it('a file the page already fetched is not fetched a second time', async () => {
    serve('A')
    await dispatch('install').settled()
    serve('B')
    const fetchedBefore = world.fetched.length

    const open = navigate()
    await open.responded
    // The scan screen's idle warm-up asks for the scanner through the worker meanwhile.
    const warm = dispatch('fetch', { url: abs('/assets/scanner-B.js'), method: 'GET', mode: 'cors' })
    await (await warm.responded!).text()
    await vi.advanceTimersByTimeAsync(6_000)
    await open.settled()

    const scannerFetches = world.fetched.slice(fetchedBefore).filter((u) => u.endsWith('/assets/scanner-B.js'))
    expect(scannerFetches).toHaveLength(1)
  })
})
