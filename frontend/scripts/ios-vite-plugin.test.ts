// The iPhone build's Vite check (scripts/ios-vite-plugin.ts), step by step, on a folder of its own in the system's temp
// directory. No build runs and nothing is sent anywhere. What is proved: a stamp left by an earlier build never
// survives a new one, whatever happens to it; only a clean, finished build is stamped; and a key, a token or the
// other profile's server anywhere in the output stops the build.
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import type { Plugin } from 'vite'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import profiles from './ios-profiles.json'
import { profileNamed, stampFor, STAMP_FILE } from './ios-build'
import { iosProfileGuard } from './ios-vite-plugin'

const TEST_API = profiles.test.apiOrigin
const RELEASE_API = profiles.release.apiOrigin
const TEST_ENV = { QRLOG_IOS_PROFILE: 'test', VITE_API_URL: TEST_API }

let root = ''
let dist = ''
const stamp = () => join(dist, STAMP_FILE)

beforeEach(() => {
  root = mkdtempSync(join(tmpdir(), 'qrlog-ios-guard-'))
  dist = join(root, 'dist')
  mkdirSync(join(dist, 'assets'), { recursive: true })
})
afterEach(() => rmSync(root, { recursive: true, force: true }))

/** The hooks of one build, called the way Vite calls them. */
function build(env: Record<string, string | undefined>) {
  const plugin: Plugin = iosProfileGuard({ env })
  const call = (name: 'config' | 'configResolved' | 'writeBundle' | 'closeBundle', ...args: unknown[]) =>
    (plugin[name] as (...a: unknown[]) => unknown).call({}, ...args)
  return {
    config: () => call('config', { root }, { command: 'build', mode: 'production' }),
    configResolved: (env: Record<string, string> = { VITE_API_URL: TEST_API }, isProduction = true) =>
      call('configResolved', { root, build: { outDir: 'dist' }, env: { MODE: 'production', ...env }, isProduction }),
    writeBundle: () => call('writeBundle'),
    closeBundle: () => call('closeBundle'),
  }
}

/** A finished test build's files: the page with its preconnect, and a script that calls the test API. */
function cleanOutput() {
  writeFileSync(join(dist, 'index.html'), `<link rel="preconnect" href="${TEST_API}" crossorigin><script src="/assets/a.js"></script>`)
  writeFileSync(join(dist, 'assets', 'a.js'), `const API="${TEST_API}";`)
  writeFileSync(join(dist, 'assets', 'logo.png'), Buffer.from([0x89, 0x50, 0x4e, 0x47, 0, 1, 2, 3]))
}

describe('a stamp from an earlier build', () => {
  it('is removed before anything else — even when the new build is refused at once', () => {
    writeFileSync(stamp(), stampFor(profileNamed('test')))
    expect(() => build({ QRLOG_IOS_PROFILE: 'staging', VITE_API_URL: TEST_API }).config()).toThrow(/must be "test" or "release"/)
    expect(existsSync(stamp())).toBe(false)
  })

  it('is removed by a web or Android build too, which is otherwise left alone', () => {
    writeFileSync(stamp(), stampFor(profileNamed('release')))
    expect(build({}).config()).toBeUndefined()
    expect(existsSync(stamp())).toBe(false)
  })

  it('is not written back by a build that failed before writing its files', () => {
    writeFileSync(stamp(), stampFor(profileNamed('test')))
    const b = build(TEST_ENV)
    expect(b.config()).toEqual({ envDir: false })
    b.configResolved()
    // No writeBundle: the bundle failed (a type error, a broken import). Vite still calls closeBundle.
    b.closeBundle()
    expect(existsSync(stamp())).toBe(false)
  })
})

describe('the settings Vite resolved', () => {
  it('refuses a VITE_ setting that arrived by another route', () => {
    const b = build(TEST_ENV)
    b.config()
    expect(() => b.configResolved({ VITE_API_URL: TEST_API, VITE_PROTOTYPES: 'on' })).toThrow(/VITE_PROTOTYPES/)
  })

  it('refuses the other profile’s server', () => {
    const b = build(TEST_ENV)
    b.config()
    expect(() => b.configResolved({ VITE_API_URL: RELEASE_API })).toThrow(/must use VITE_API_URL/)
  })

  it('refuses anything but a production build', () => {
    const b = build(TEST_ENV)
    b.config()
    expect(() => b.configResolved({ VITE_API_URL: TEST_API }, false)).toThrow(/production build/)
  })
})

describe('the finished files', () => {
  function finish(): () => void {
    const b = build(TEST_ENV)
    b.config()
    b.configResolved()
    b.writeBundle()
    return () => b.closeBundle()
  }

  it('a clean test build gets the test stamp, and only then', () => {
    cleanOutput()
    finish()()
    expect(readFileSync(stamp(), 'utf8')).toBe(stampFor(profileNamed('test')))
  })

  it('keeps Android App Links and the service worker on the web only', () => {
    cleanOutput()
    mkdirSync(join(dist, '.well-known'))
    const association = join(dist, '.well-known', 'assetlinks.json')
    const worker = join(dist, 'sw.js')
    writeFileSync(association, 'az.qrlog.app')
    writeFileSync(worker, '// web only')
    const web = build({})
    web.config()
    web.configResolved({})
    web.writeBundle()
    web.closeBundle()
    expect(existsSync(association)).toBe(true)
    expect(existsSync(worker)).toBe(true)
    finish()()
    expect(existsSync(association)).toBe(false)
    expect(existsSync(worker)).toBe(false)
    expect(existsSync(stamp())).toBe(true)
  })

  it('allows the test ID but rejects the production ID elsewhere in the bundle', () => {
    cleanOutput()
    writeFileSync(join(dist, 'assets', 'identity.js'), 'az.qrlog.app.dev')
    finish()()
    writeFileSync(join(dist, 'assets', 'identity.js'), 'az.qrlog.app')
    expect(finish()).toThrow(/production bundle ID/)
    expect(existsSync(stamp())).toBe(false)
  })

  it('the release server in a test build: refused, no stamp', () => {
    cleanOutput()
    writeFileSync(join(dist, 'assets', 'b.js'), `fetch("${RELEASE_API}/api/x")`)
    expect(finish()).toThrow(`assets/b.js: contains ${RELEASE_API}`)
    expect(existsSync(stamp())).toBe(false)
  })

  it('a signing key or settings file copied in from public/: refused by its name, whatever is inside', () => {
    for (const name of ['AuthKey_ABC123.p8', 'dist.p12', 'QRLog.mobileprovision', '.env.production', 'server.key']) {
      cleanOutput()
      writeFileSync(join(dist, name), 'x')
      expect(finish()).toThrow(`${name}: a key, certificate or settings file is in the build`)
      expect(existsSync(stamp())).toBe(false)
      rmSync(join(dist, name))
    }
  })

  it('a key inside a file that is not text (an image): still found', () => {
    cleanOutput()
    writeFileSync(join(dist, 'assets', 'logo.png'), Buffer.concat([Buffer.from([0x89, 0x50]), Buffer.from('-----BEGIN PRIVATE KEY-----')]))
    expect(finish()).toThrow('assets/logo.png: contains a private key')
    expect(existsSync(stamp())).toBe(false)
  })

  it('a signed token or a developer’s Mac folder baked into a script: refused', () => {
    cleanOutput()
    const token = 'eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJzeW50aGV0aWMifQ.sig'
    writeFileSync(join(dist, 'assets', 'c.js'), `const t="${token}";const p="/Users/someone/app/src/x.ts";`)
    const run = finish()
    expect(run).toThrow('assets/c.js: contains a signed token (JWT)')
    expect(run).toThrow('assets/c.js: contains a path from the build machine')
    expect(existsSync(stamp())).toBe(false)
  })

  it('no preconnect to the test API: refused', () => {
    cleanOutput()
    writeFileSync(join(dist, 'index.html'), '<script src="/assets/a.js"></script>')
    expect(finish()).toThrow(`index.html: no preconnect to ${TEST_API}`)
    expect(existsSync(stamp())).toBe(false)
  })
})
