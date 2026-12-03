import { existsSync, readFileSync } from 'node:fs'
import { defineConfig, type Plugin } from 'vite'
import { configDefaults } from 'vitest/config'
import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'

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

// https://vite.dev/config/
export default defineConfig({
  define: { __BUILD_ID__: JSON.stringify(buildId) },
  plugins: [react(), tailwindcss(), apiPreconnect()],
  server: {
    port: 5173,
    host: true,
  },
  build: {
    // Minification is back on (was disabled when the deploy box was a 4 GB Hetzner with no swap and
    // the esbuild pass thrashed at "rendering chunks"; the current server has 12 GB, so the reason
    // it was turned off is gone).
    minify: 'esbuild',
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
