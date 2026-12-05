/* QRLog service worker — app-shell offline support.
 *
 * The prerequisite for offline check-in: without this the PWA cannot even open with no connection
 * (the browser shows "you're offline"). Strategy chosen to avoid the stale-bundle trap that kept a
 * service worker out until now:
 *
 *   - Navigation (HTML): NETWORK-FIRST — online always serves the freshest index.html (so a deploy is
 *     picked up immediately); only with no connection does it fall back to the cached shell.
 *   - Hashed build assets (/assets/*): cache-first — their names change every build, so a cached copy
 *     is never stale.
 *   - Stable-named assets (PWA icons, the manifest, favicon, fonts): NETWORK-FIRST. These keep the SAME
 *     filename across builds, so cache-first would pin the very first version forever — that is exactly
 *     how a rebranded / new company kept installing with the old (Bakı Abadlıq) icon. Online serves the
 *     current file; the cached copy is only the offline fallback.
 *   - /version.json and everything cross-origin (the API on api.qrlog.az, photos on R2): never touched.
 *     They go straight to the network, so the update check (useAppUpdate) and every auth/tenant-scoped
 *     request always see the truth and nothing sensitive is ever cached.
 *
 * Bump CACHE to force-invalidate on a breaking service-worker change (activate deletes every other
 * cache — v1→v2 evicted the stale Bakı Abadlıq icons from existing installs, and v2→v3 does the same
 * for bax after it was corrected to Green Garden, and v3→v4 for the QRLog wordmark itself, which was
 * replaced with the clean one — the old file was a sheet with the square mark and a divider baked in;
 * v4→v5 evicts shells poisoned by the 502-caching bug below; v5→v6 lets go, once, of every earlier
 * build's bundles, which nothing deleted until now — see keepShell).
 *
 * Keeping the files a page loads only later (offlineOf, Faza 1.1 N3) needed no bump: nothing kept is wrong, only
 * missing, and this worker's own install keeps them for every phone that takes it.
 */
const CACHE = 'qrlog-shell-v6'
const SHELL = '/index.html'

/** The build files a shell names: its entry script, its stylesheet, its preloads. */
const ASSET_REF = /\/assets\/[^"'\s)<>]+/g

/**
 * How long opening the app waits for the network's page before it opens the one on the phone (audit
 * 03.12.2026, P2-10). With no limit, a weak line held the app on a blank screen until the browser gave up
 * — often half a minute — when the phone had a perfectly good copy. The network's page still arrives and
 * is kept for the next opening; the app's own update check (useAppUpdate) offers the newer build.
 */
const SHELL_PATIENCE_MS = 3000

/** The page names in this shell's HTML. */
function assetsOf(html) {
  return new Set(html.match(ASSET_REF) || [])
}

/**
 * The files the page loads only LATER, named by the build in <meta name="qrlog-offline"> (vite.config.ts): the QR
 * library and the employee screens loaded on demand. They were never kept — the shell does not load them — so an
 * iPhone opening the scanner or /field on a weak line or with none asked the network for them: «Importing a module
 * script failed» (Faza 1.1, N3). Part of assetsOf too, so they are kept and let go of with the build they belong to.
 */
function offlineOf(html) {
  const meta = html.match(/<meta[^>]*name="qrlog-offline"[^>]*>/)
  const content = meta && meta[0].match(/content="([^"]*)"/)
  return new Set(content ? content[1].split(/\s+/).filter((a) => a.startsWith('/assets/')) : [])
}

/**
 * How long after a page is shown from the network its later files are fetched: out of the way of the page's own
 * download on a weak line — by then the scan screen's idle warm-up has usually fetched the QR library itself.
 */
const OFFLINE_FILES_AFTER_MS = 5000

/** Each file not kept yet is fetched and kept. A file that fails is left for the next opening. */
function keepFiles(cache, files) {
  return Promise.all([...files].map((a) => cache.match(a).then((hit) => hit || cache.add(a)).catch(() => {})))
}

/** The build files of shells replaced while a page may still have been loading them — deleted later. */
const STALE = '/__stale-assets.json'

async function staleList(cache) {
  const kept = await cache.match(STALE)
  try {
    return kept ? new Set(await kept.json()) : new Set()
  } catch {
    return new Set()
  }
}

/**
 * Keep a page fetched from the network as the shell, and let go of the build files only the shells it
 * replaces named — an entry bundle and a stylesheet, half a megabyte or more a build. They were never
 * deleted: every deploy added a build to every phone and none left (audit 03.12.2026, P2-10).
 *
 * `shown`: this new page is the one being opened. Then the old files go at once. Otherwise — the app was
 * opened from the cached shell (a slow line), or the worker is installing — the page on screen may still be
 * loading the old bundle: its files are only written down (STALE), to go at the next opening that shows
 * the network's page; and the files the new shell names are fetched now, so the next opening works with no
 * signal at all (P2-15).
 */
async function keepShell(res, shown) {
  const cache = await caches.open(CACHE)
  const html = await res.clone().text()
  const replaced = await cache.match(SHELL)
  await cache.put(SHELL, res)
  const wanted = assetsOf(html)
  const stale = await staleList(cache)
  if (replaced) for (const a of assetsOf(await replaced.text())) stale.add(a)
  for (const a of wanted) stale.delete(a)
  if (!shown) {
    await cache.put(STALE, new Response(JSON.stringify([...stale])))
    await keepFiles(cache, wanted)
    return
  }
  await Promise.all([...stale].map((a) => cache.delete(a)))
  await cache.delete(STALE)
  // The page being shown loads its entry and stylesheet itself; what it loads only later is fetched now (N3), so the
  // next opening with no signal has the scanner and the field screen too.
  const later = offlineOf(html)
  if (later.size === 0) return
  await new Promise((resolve) => setTimeout(resolve, OFFLINE_FILES_AFTER_MS))
  await keepFiles(cache, later)
}

self.addEventListener('install', (event) => {
  // Take over as soon as installed rather than waiting for every tab to close.
  self.skipWaiting()
  // The shell AND the files it names (audit 03.12.2026, P2-15). The first page was loaded before this
  // worker existed, so none of its files went through it: the shell alone was cached, and the app could
  // not open offline until it had been opened online a second time.
  event.waitUntil(
    fetch(SHELL, { cache: 'no-store' })
      .then((res) => (res.ok ? keepShell(res, false) : undefined))
      .catch(() => {}),
  )
})

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches
      .keys()
      .then((keys) => Promise.all(keys.filter((k) => k !== CACHE).map((k) => caches.delete(k))))
      .then(() => self.clients.claim()),
  )
})

self.addEventListener('fetch', (event) => {
  const req = event.request
  if (req.method !== 'GET') return

  const url = new URL(req.url)

  // Only the app shell (same origin). The API is another subdomain and R2 another host — leave those
  // entirely to the network so nothing auth/tenant-scoped is ever cached.
  if (url.origin !== self.location.origin) return

  // The staleness check must always read the real server value — never intercept it.
  if (url.pathname === '/version.json') return

  // App navigation: network-first, cached shell as the fallback — for BOTH ways the network can
  // fail. A dead connection rejects the fetch and lands in the catch; but a deploy window does not:
  // Caddy answers 502 FOR the container being swapped, the fetch fulfils, and this handler used to
  // hand that error page to the user — and, having no res.ok check, to CACHE it as the shell, so
  // even the offline fallback was poisoned until the next good load. That pair is how a worker
  // standing at the poster with full signal "couldn't scan out" on 2026-09-04: the app never opened,
  // so the offline queue never got the chance to save the tap. Only a real page is shown or cached;
  // a 5xx is served only when there is no cached shell at all to stand in for it.
  //
  // And a third way: the network answering slowly. With a shell on the phone, opening waits for the
  // network at most SHELL_PATIENCE_MS; the network's page is still kept for next time (P2-10).
  if (req.mode === 'navigate') {
    const network = fetch(req)
    event.respondWith(
      (async () => {
        const cached = await caches.match(SHELL)
        let timer
        const late = new Promise((resolve) => {
          if (cached) timer = setTimeout(() => resolve('late'), SHELL_PATIENCE_MS)
        })
        let res
        try {
          res = await Promise.race([network, late])
        } catch {
          clearTimeout(timer)
          return cached || Response.error()
        }
        if (res === 'late') {
          // Opened from the phone. The page from the network becomes the shell for next time — without
          // pruning: the page opening now is loading the bundle the cached shell names.
          event.waitUntil(network.then((r) => (r.ok ? keepShell(r, false) : undefined)).catch(() => {}))
          return cached
        }
        clearTimeout(timer)
        if (res.ok) {
          event.waitUntil(keepShell(res.clone(), true).catch(() => {}))
          return res
        }
        return cached || res
      })(),
    )
    return
  }

  // Hashed build assets (/assets/*): cache-first — filenames change every build, so never stale.
  if (url.pathname.startsWith('/assets/')) {
    event.respondWith(
      caches.match(req).then(
        (cached) =>
          cached ||
          fetch(req).then((res) => {
            if (res.ok) {
              const copy = res.clone()
              caches.open(CACHE).then((c) => c.put(req, copy)).catch(() => {})
            }
            return res
          }),
      ),
    )
    return
  }

  // Stable-named assets (PWA icons, manifest, favicon, fonts): NETWORK-FIRST. They keep the same name
  // across builds, so cache-first would serve the first version forever — the install-icon bug. Online
  // updates the cache; the cached copy is only the offline fallback.
  if (/\.(?:png|jpe?g|gif|svg|ico|webmanifest|woff2?|ttf)$/.test(url.pathname)) {
    event.respondWith(
      fetch(req)
        .then((res) => {
          if (res.ok) {
            const copy = res.clone()
            caches.open(CACHE).then((c) => c.put(req, copy)).catch(() => {})
            return res
          }
          // Same deploy-window 502 as navigations: prefer the last good copy over the error page.
          return caches.match(req).then((cached) => cached || res)
        })
        .catch(() => caches.match(req).then((r) => r || Response.error())),
    )
    return
  }

  // Anything else: default network handling (no respondWith).
})

/* --- Web Push -------------------------------------------------------------
 * The server sends {title, body, url} (see WebPushSender). Used for the
 * "you forgot to check out" reminder — the one nudge that reaches an employee
 * who has already left the building. */
/* One notification per topic: a second one of a topic replaces the first rather than stacking.
 * The attendance feed (someone checked in / out / was late, or its summary — the notification module's pushes, which
 * open a person's profile or the center) is a topic of its own: a burst of arrivals replaces the previous arrival, and
 * never anything else on the screen — not the person's own check-out reminder, and not a staff alert («X cannot clock
 * in»), which arrives at exactly the hour the arrivals do. Everything else keeps the one shared topic it always had. */
function pushTag(data) {
  if (data && typeof data.tag === 'string' && data.tag) return data.tag
  const url = (data && data.url) || ''
  if (url.startsWith('/admin/notifications') || url.startsWith('/admin/employees/')) return 'qrlog-attendance'
  return 'qrlog-checkout'
}

self.addEventListener('push', (event) => {
  let data = {}
  try {
    data = event.data ? event.data.json() : {}
  } catch {
    data = { body: event.data ? event.data.text() : '' }
  }
  const title = data.title || 'QRLog'
  event.waitUntil(
    self.registration.showNotification(title, {
      body: data.body || '',
      icon: '/icon-192.png',
      badge: '/icon-192.png',
      tag: pushTag(data),
      renotify: true,
      data: { url: data.url || '/' },
    }),
  )
})

self.addEventListener('notificationclick', (event) => {
  event.notification.close()
  const target = (event.notification.data && event.notification.data.url) || '/'
  event.waitUntil(
    self.clients.matchAll({ type: 'window', includeUncontrolled: true }).then((clients) => {
      // Focus an already-open tab of the app rather than opening a second one.
      for (const client of clients) {
        if ('focus' in client) {
          client.navigate(target).catch(() => {})
          return client.focus()
        }
      }
      return self.clients.openWindow(target)
    }),
  )
})
