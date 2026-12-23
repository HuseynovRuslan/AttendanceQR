/**
 * The iPhone app's build check, as a Vite plugin; scripts/ios-build.ts explains why it exists. vite.config.ts adds
 * it to every build, but it does something only for `vite build` with QRLOG_IOS_PROFILE set (scripts/build-ios.mjs
 * sets it). A web or Android build, the dev server and the tests never see it.
 *
 * It lives in its own file, not inside vite.config.ts, so that scripts/ios-vite-plugin.test.ts can call each step
 * on a folder of its own, without running a build.
 */
import { readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { join, relative, resolve, sep } from 'node:path'
import type { Plugin } from 'vite'
import {
  checkBuildEnv, checkPreconnect, findProblems, PROFILE_ENV, stampFor, STAMP_FILE, type Profile,
} from './ios-build'

type Env = Record<string, string | undefined>

/**
 * `env` is the environment the build was started with. Only the tests pass one; a real build reads its own
 * (process.env), so a test can never be affected by a VITE_ setting that happens to be in the terminal.
 */
export function iosProfileGuard(options: { env?: Env } = {}): Plugin {
  let profile: Profile | null = null
  let outDir = ''
  let iosDir = ''
  let written = false
  return {
    name: 'qrlog-ios-profile-guard',
    apply: 'build',
    config(userConfig) {
      // Before anything else, for every build: remove the stamp an earlier build left. A build that fails part
      // way (here, in the type check, or in the checks below) must not leave dist/ looking like a checked iPhone
      // build, or `npx cap sync ios` would copy the old files in without a word.
      const outDirAtStart = resolve(userConfig.root ?? process.cwd(), userConfig.build?.outDir ?? 'dist')
      rmSync(join(outDirAtStart, STAMP_FILE), { force: true })

      profile = checkBuildEnv(options.env ?? process.env)
      // An iPhone build reads no .env file at all: a developer's local settings must not end up in the app.
      return profile ? { envDir: false } : undefined
    },
    configResolved(config) {
      iosDir = resolve(config.root, 'ios')
      outDir = resolve(config.root, config.build.outDir)
      if (!profile) return
      // Check again with the settings Vite actually resolved, in case one arrived by another route.
      checkBuildEnv({ ...config.env, [PROFILE_ENV]: profile.name })
      // NODE_ENV=development from the terminal would make Vite pack React's development build and other
      // debugging aids into the app. scripts/build-ios.mjs sets production; this refuses anything else.
      if (!config.isProduction) {
        throw new Error(`The ${profile.name} iPhone build must be a production build: NODE_ENV is "${process.env.NODE_ENV ?? ''}".`)
      }
    },
    // Keep seasonal files outside public/ and the shared entry graph. Only the
    // verified test profile reads them, so web builds need no native directory.
    generateBundle() {
      if (profile?.name !== 'test') return
      const fileName = 'QRLog-Winter-Intro.png'
      this.emitFile({ type: 'asset', fileName, source: readFileSync(join(iosDir, fileName)) })
    },
    transformIndexHtml(html) {
      if (!profile) return
      const page = edgeToEdge(html)
      if (profile.name !== 'test') return page
      const startup = readFileSync(join(iosDir, 'winter-start.js'), 'utf8')
      return { html: page, tags: [{ tag: 'script', children: startup, injectTo: 'body' }] }
    },
    writeBundle() {
      written = true
    },
    closeBundle() {
      // Nothing to check when the build failed before writing: its own error is the one to show.
      if (!profile || !written) return
      // Vite copies the website's Android App Links association and service worker from public/.
      // Neither belongs in WKWebView. Only remove the generated iOS copies, before stamping.
      const files = distFiles(outDir)
      for (const path of ['.well-known/assetlinks.json', 'sw.js']) {
        const index = files.findIndex(file => file.path === path)
        if (index < 0) continue
        rmSync(join(outDir, path))
        files.splice(index, 1)
      }
      const indexHtml = files.find((file) => file.path === 'index.html')?.text ?? ''
      const problems = [...findProblems(files, profile), ...checkPreconnect(indexHtml, profile)]
      if (problems.length > 0) {
        throw new Error(`The ${profile.name} iPhone build is not clean:\n  ${problems.join('\n  ')}`)
      }
      // Only a clean build gets the stamp that `npx cap sync ios` asks for (capacitor.config.ts).
      writeFileSync(join(outDir, STAMP_FILE), stampFor(profile))
    },
  }
}

/**
 * The iPhone app's page covers the whole screen, clock and home line included (capacitor.config.ts). Two things in
 * index.html make that work, and only this build gets them, so the website and the Android app stay as they are:
 * `viewport-fit=cover` makes iOS tell the page how much room those two need, and the class switches on the spacing
 * in src/index.css. A page this cannot change is refused: the header would sit under the clock.
 */
export function edgeToEdge(html: string): string {
  const changes: [RegExp, string][] = [
    [/<html lang="az">/g, '<html lang="az" class="ios-app">'],
    [/(<meta name="viewport" content="[^"]*)(" \/>)/g, '$1, viewport-fit=cover$2'],
  ]
  return changes.reduce((page, [pattern, replacement]) => {
    if (page.match(pattern)?.length !== 1 || page.includes('viewport-fit=cover')) {
      throw new Error(`index.html changed: expected exactly one ${pattern.source} for the iPhone build.`)
    }
    return page.replace(pattern, replacement)
  }, html)
}

/** Files read as text, so that the checks see what the app will read. Every other file is read byte by byte. */
const TEXT_FILE = /\.(html|m?js|css|json|webmanifest|svg|txt|map|xml)$/i

/**
 * Every file under `dir`, with its path relative to `dir` written with forward slashes. Images, fonts and any
 * file of an unexpected kind are checked too: a key copied into public/ by mistake would ship like any other file.
 */
export function distFiles(dir: string): { path: string; text: string }[] {
  return readdirSync(dir, { recursive: true, withFileTypes: true })
    .filter((entry) => entry.isFile())
    .map((entry) => {
      const full = join(entry.parentPath, entry.name)
      const bytes = readFileSync(full)
      return {
        path: relative(dir, full).split(sep).join('/'),
        // latin1 keeps one character per byte, so a key's text inside a binary file is still found.
        text: bytes.toString(TEXT_FILE.test(entry.name) ? 'utf8' : 'latin1'),
      }
    })
}
