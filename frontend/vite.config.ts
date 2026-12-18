import { existsSync, readFileSync } from 'node:fs'
import { defineConfig, type Plugin } from 'vite'
import { configDefaults } from 'vitest/config'
import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'
// The iPhone app's build check (scripts/ios-vite-plugin.ts). It does nothing unless QRLOG_IOS_PROFILE is set.
import { iosProfileGuard } from './scripts/ios-vite-plugin'

// Bake the id of THIS build into the bundle. The app compares it against /version.json to know it is
// stale. Reading the id from the server on first load instead would be circular: a stale bundle would
// adopt the new id as its own and never notice it needs replacing. `scripts/version.mjs` writes the
// file just before this config is read (see the `build` script).
const buildId: string = existsSync('public/version.json')
  ? (JSON.parse(readFileSync('public/version.json', 'utf8')).buildId as string)
  : 'dev'

// The API lives on another host than the page: a name to look up, a connection and its TLS to open — three
// or four round trips, a second or two on a weak line, and they used to begin only after the bundle had
// come down and run. Asked for in the page's head they are made meanwhile. `crossorigin` because the API is
// called without cookies, and the browser keeps such connections apart from the ones with them.
function apiPreconnect(): Plugin {
  let api: string | undefined
  return {
    name: 'qrlog-api-preconnect',
    configResolved(config) { api = config.env.VITE_API_URL as string | undefined },
    transformIndexHtml() {
      return api?.startsWith('https://')
        ? [{ tag: 'link', attrs: { rel: 'preconnect', href: new URL(api).origin, crossorigin: true }, injectTo: 'head-prepend' }]
        : []
    },
  }
}

// The files an employee's morning needs that index.html does not name: the QR library and the employee screens that
// are loaded on demand, with whatever they import that the entry does not. The service worker keeps the files a shell
// names (public/sw.js), so it never kept these: an iPhone opening /scan or /field on a weak line, or after a deploy,
// asked the network for them — «Importing a module script failed» (Faza 1.1, N3). Named here in a meta tag the browser
// ignores and the worker reads.
//
// SiteVisitPage («Ziyarətlər», a company's own module) is here because a visit is made where the signal is worst: kept
// only once opened, the screen would not open offline for somebody who had not used it online first. ~5 kB gzipped,
// fetched once per build in the background — the same trade the field screen made.
const OFFLINE_MODULES = [
  '/node_modules/html5-qrcode/', '/src/pages/FieldVisitsPage.tsx', '/src/pages/VotePage.tsx', '/src/pages/SiteVisitPage.tsx',
]

function offlineChunks(): Plugin {
  return {
    name: 'qrlog-offline-chunks',
    apply: 'build',
    transformIndexHtml: {
      order: 'post',
      handler(html, ctx) {
        const bundle = ctx.bundle
        if (!bundle) return []
        const files = new Set<string>()
        const add = (fileName: string) => {
          const item = bundle[fileName]
          if (!item || files.has(fileName)) return
          files.add(fileName)
          if (item.type !== 'chunk') return
          item.imports.forEach(add)
          item.viteMetadata?.importedCss.forEach(add)
        }
        for (const item of Object.values(bundle)) {
          const id = item.type === 'chunk' ? (item.facadeModuleId ?? '').replace(/\\/g, '/') : ''
          if (item.type === 'chunk' && item.isDynamicEntry && OFFLINE_MODULES.some((m) => id.includes(m))) add(item.fileName)
        }
        // What the page names already, it loads itself (and the worker keeps it as part of the shell).
        const named = [...files].filter((f) => !html.includes(`/${f}`)).map((f) => `/${f}`).sort()
        return named.length
          ? [{ tag: 'meta', attrs: { name: 'qrlog-offline', content: named.join(' ') }, injectTo: 'head' }]
          : []
      },
    },
  }
}

// https://vite.dev/config/
export default defineConfig({
  define: { __BUILD_ID__: JSON.stringify(buildId) },
  plugins: [react(), tailwindcss(), apiPreconnect(), offlineChunks(), iosProfileGuard()],
  server: {
    port: 5173,
    host: true,
  },
  build: {
    // Minification is back on (was disabled when the deploy box was a 4 GB Hetzner with no swap and
    // the esbuild pass thrashed at "rendering chunks"; the current server has 12 GB, so the reason
    // it was turned off is gone).
    minify: 'esbuild',
    rollupOptions: {
      output: {
        // Rollup's CommonJS helpers in a chunk of their own. The QR library's chunk used one of them from the app's
        // entry, so its name changed with every deploy: 110 kB downloaded again each time, and a page still on the
        // previous build asked for a file the server no longer had (N3). Now its name changes only with its content.
        manualChunks: (id) => (id.includes('commonjsHelpers') ? 'cjs-helpers' : undefined),
      },
    },
  },
  test: {
    environment: 'node',
    // Pin the clock's zone. The formatters turn UTC instants into local wall-clock time, so their
    // tests assert Baku times — which would fail on any machine that is not UTC+4 (a CI box in UTC,
    // a laptop abroad). Everyone who uses this app is in Baku; the tests should say so out loud
    // rather than depend on where they happen to run.
    env: { TZ: 'Asia/Baku' },
    // e2e/ holds Playwright specs (`npm run e2e`); vitest would pick up their *.spec.ts and fail.
    exclude: [...configDefaults.exclude, 'e2e/**'],
  },
})
