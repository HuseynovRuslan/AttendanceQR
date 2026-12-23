// The iPhone build's safety checks (scripts/ios-build.ts) and the real capacitor.config.ts, loaded the way the
// Capacitor command line loads it. No build runs here and nothing is sent anywhere.
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { afterEach, describe, expect, it, vi } from 'vitest'
import profiles from './ios-profiles.json'
import {
  checkBuildEnv, checkPreconnect, cliPlatform, findProblems, pickPlatformConfig, profileNamed, stampFor,
} from './ios-build'

const TEST_API = profiles.test.apiOrigin
const RELEASE_API = profiles.release.apiOrigin
const test = profileNamed('test')
const release = profileNamed('release')

/** A command line as Node gives it: the program, the script, then the words typed after `npx cap`. */
const cap = (...words: string[]) => ['node', 'capacitor', ...words]

describe('profiles', () => {
  it('knows exactly two, test and release', () => {
    expect(test).toEqual({ name: 'test', apiOrigin: TEST_API, bundleId: 'az.qrlog.app.dev' })
    expect(release).toEqual({ name: 'release', apiOrigin: RELEASE_API, bundleId: 'az.qrlog.app' })
  })

  it('refuses an empty, misspelled or unknown name', () => {
    for (const name of [undefined, '', 'TEST', 'Release', 'prod', 'staging', ' test']) {
      expect(() => profileNamed(name)).toThrow(/QRLOG_IOS_PROFILE/)
    }
  })

  it('keeps the two servers apart: neither address is part of the other', () => {
    expect(TEST_API).not.toBe(RELEASE_API)
    expect(TEST_API.includes(RELEASE_API)).toBe(false)
    expect(RELEASE_API.includes(TEST_API)).toBe(false)
    for (const origin of [TEST_API, RELEASE_API]) expect(new URL(origin).origin).toBe(origin)
  })
})

describe('checkBuildEnv: the settings a build starts with', () => {
  it('leaves a web or Android build alone, whatever else is set', () => {
    expect(checkBuildEnv({})).toBeNull()
    expect(checkBuildEnv({ VITE_API_URL: 'http://localhost:5103', VITE_PROTOTYPES: 'on' })).toBeNull()
  })

  it('accepts each profile with its own API only', () => {
    expect(checkBuildEnv({ QRLOG_IOS_PROFILE: 'test', VITE_API_URL: TEST_API })).toEqual(test)
    expect(checkBuildEnv({ QRLOG_IOS_PROFILE: 'release', VITE_API_URL: RELEASE_API })).toEqual(release)
  })

  it('refuses a test build pointed at production, and a release build pointed at the test server', () => {
    expect(() => checkBuildEnv({ QRLOG_IOS_PROFILE: 'test', VITE_API_URL: RELEASE_API })).toThrow(/test iPhone build/)
    expect(() => checkBuildEnv({ QRLOG_IOS_PROFILE: 'release', VITE_API_URL: TEST_API })).toThrow(/release iPhone build/)
  })

  it('refuses an address that is only nearly right, or missing', () => {
    const nearly = [TEST_API.replace('https://', 'http://'), `${TEST_API}/`, `${TEST_API}/api`, '', undefined, 'http://localhost:5103']
    for (const url of nearly) {
      expect(() => checkBuildEnv({ QRLOG_IOS_PROFILE: 'test', VITE_API_URL: url })).toThrow(/VITE_API_URL/)
    }
  })

  it('refuses an empty or unknown profile', () => {
    expect(() => checkBuildEnv({ QRLOG_IOS_PROFILE: '', VITE_API_URL: TEST_API })).toThrow(/QRLOG_IOS_PROFILE/)
    expect(() => checkBuildEnv({ QRLOG_IOS_PROFILE: 'staging', VITE_API_URL: TEST_API })).toThrow(/QRLOG_IOS_PROFILE/)
  })

  it('refuses every other VITE_ setting, the prototype switch and lower-case spellings included', () => {
    for (const extra of ['VITE_PROTOTYPES', 'VITE_CARTO_KEY', 'VITE_ANYTHING', 'vite_api_url']) {
      expect(() => checkBuildEnv({ QRLOG_IOS_PROFILE: 'test', VITE_API_URL: TEST_API, [extra]: 'on' }))
        .toThrow(new RegExp(extra))
    }
  })

  it('ignores the names Vite adds itself (MODE, PROD, BASE_URL…)', () => {
    const resolved = { BASE_URL: '/', MODE: 'production', DEV: 'false', PROD: 'true', SSR: 'false' }
    expect(checkBuildEnv({ ...resolved, QRLOG_IOS_PROFILE: 'test', VITE_API_URL: TEST_API })).toEqual(test)
  })
})

describe('findProblems: the finished files', () => {
  const clean = [
    { path: 'index.html', text: `<link rel="preconnect" href="${TEST_API}" crossorigin>` },
    { path: 'assets/index-a1b2.js', text: `const API_BASE_URL = "${TEST_API}";` },
  ]

  it('passes a clean test build', () => {
    expect(findProblems(clean, test)).toEqual([])
  })

  it('finds the other profile’s server, in either direction', () => {
    expect(findProblems([{ path: 'assets/a.js', text: `fetch("${RELEASE_API}/api")` }], test))
      .toEqual([`assets/a.js: contains ${RELEASE_API}`])
    expect(findProblems([{ path: 'assets/a.js', text: `fetch("${TEST_API}/api")` }], release))
      .toEqual([`assets/a.js: contains ${TEST_API}`])
    expect(findProblems([{ path: 'assets/a.js', text: `fetch("${RELEASE_API}/api")` }], release)).toEqual([])
  })

  it('finds the developer API, a private key, a build-machine path and a design prototype', () => {
    const files = [
      { path: 'assets/b.js', text: '"http://localhost:5103"' },
      { path: 'version.json', text: '-----BEGIN PRIVATE KEY-----' },
      { path: 'assets/c.js', text: 'sourceRoot:"C:\\\\Users\\\\someone\\\\app"' },
      { path: 'assets/d.js', text: '"/home/runner/work/app/src/x.ts"' },
      { path: 'assets/ProtoApp-9f8e.js', text: '' },
    ]
    expect(findProblems(files, test)).toEqual([
      'assets/b.js: contains localhost:5103',
      'version.json: contains -----BEGIN',
      'version.json: contains a private key',
      'assets/c.js: contains a path from the build machine',
      'assets/d.js: contains a path from the build machine',
      'assets/ProtoApp-9f8e.js: a design prototype is in the build',
    ])
  })
})

describe('checkPreconnect', () => {
  it('wants exactly one early connection, to this profile’s API', () => {
    expect(checkPreconnect(`<link rel="preconnect" href="${TEST_API}" crossorigin>`, test)).toEqual([])
    expect(checkPreconnect('<html></html>', test)).toEqual([`index.html: no preconnect to ${TEST_API}`])
    expect(checkPreconnect(`<link rel="preconnect" href="${RELEASE_API}" crossorigin>`, test))
      .toEqual([`index.html: preconnect to ${RELEASE_API}`])
  })
})

describe('cliPlatform: which platform a Capacitor command is for', () => {
  it('reads the platform anywhere on the line, in any case', () => {
    expect(cliPlatform(cap('sync', 'android'))).toBe('android')
    expect(cliPlatform(cap('sync', 'ios'))).toBe('ios')
    expect(cliPlatform(cap('SYNC', 'IOS'))).toBe('ios')
    expect(cliPlatform(cap('run', 'ios', '--target', 'x'))).toBe('ios')
  })

  it('refuses a copying command with no platform', () => {
    for (const command of ['sync', 'copy', 'update', 'add', 'run', 'build', 'open']) {
      expect(() => cliPlatform(cap(command))).toThrow(/Name the platform/)
      expect(() => cliPlatform(cap('--verbose', command))).toThrow(/Name the platform/)
    }
  })

  it('refuses two platforms at once', () => {
    expect(() => cliPlatform(cap('sync', 'android', 'ios'))).toThrow(/one platform at a time/)
  })

  it('lets other commands and the tool’s background helper through', () => {
    for (const words of [[], ['ls'], ['doctor'], ['telemetry', 'off'], ['config'], ['📡']]) {
      expect(cliPlatform(cap(...words))).toBeNull()
    }
  })
})

describe('pickPlatformConfig', () => {
  const android = { appId: 'az.qrlog.app', server: { url: 'https://example.invalid' } }
  const ios = { appId: 'az.qrlog.app' }
  const pick = (argv: string[], env: Record<string, string | undefined>, stamp: string | null) =>
    pickPlatformConfig({ argv, env, android, ios: () => ios, readStamp: () => stamp })

  it('gives Android its own object, untouched, whatever the iPhone settings say', () => {
    expect(pick(cap('sync', 'android'), { QRLOG_IOS_PROFILE: 'release' }, null)).toBe(android)
    expect(pick(cap('ls'), {}, null)).toBe(android)
  })

  it('gives the iPhone its settings only for a named profile with a matching stamp', () => {
    expect(pick(cap('sync', 'ios'), { QRLOG_IOS_PROFILE: 'test' }, stampFor(test))).toBe(ios)
    expect(pick(cap('sync', 'ios'), { QRLOG_IOS_PROFILE: 'release' }, stampFor(release))).toBe(ios)
  })

  it('refuses the iPhone without a profile, without a stamp, or with another profile’s stamp', () => {
    expect(() => pick(cap('sync', 'ios'), {}, stampFor(test))).toThrow(/QRLOG_IOS_PROFILE/)
    expect(() => pick(cap('sync', 'ios'), { QRLOG_IOS_PROFILE: 'test' }, null)).toThrow(/no qrlog-profile\.json/)
    expect(() => pick(cap('sync', 'ios'), { QRLOG_IOS_PROFILE: 'release' }, stampFor(test))).toThrow(/built for "test"/)
    expect(() => pick(cap('sync', 'ios'), { QRLOG_IOS_PROFILE: 'test' }, stampFor(release))).toThrow(/built for "release"/)
    expect(() => pick(cap('sync', 'ios'), { QRLOG_IOS_PROFILE: 'test' }, 'not json')).toThrow(/built for "an unknown profile"/)
    const forged = JSON.stringify({ profile: 'test', apiOrigin: RELEASE_API })
    expect(() => pick(cap('sync', 'ios'), { QRLOG_IOS_PROFILE: 'test' }, forged)).toThrow(/another API/)
  })
})

describe('capacitor.config.ts, loaded the way the Capacitor command line loads it', () => {
  // The command line compiles the file to CommonJS with TypeScript and requires it (@capacitor/cli,
  // dist/util/node.js). Doing the same here proves the file and its imports load outside Vite.
  const require = createRequire(import.meta.url)
  const { requireTS } = require('@capacitor/cli/dist/util/node.js') as {
    requireTS: (ts: unknown, path: string) => { default: unknown }
  }
  const ts = require('typescript') as unknown
  const configPath = fileURLToPath(new URL('../capacitor.config.ts', import.meta.url))
  const extensions = require.extensions as Record<string, unknown>

  const savedArgv = process.argv
  const savedProfile = process.env.QRLOG_IOS_PROFILE
  afterEach(() => {
    process.argv = savedArgv
    if (savedProfile === undefined) delete process.env.QRLOG_IOS_PROFILE
    else process.env.QRLOG_IOS_PROFILE = savedProfile
  })

  function load(argv: string[]): unknown {
    process.argv = argv
    // requireTS removes Node's own handler for .ts files when it finishes; put it back for the other tests.
    const nodeOwnTs = extensions['.ts']
    try {
      return requireTS(ts, configPath).default
    } finally {
      if (nodeOwnTs !== undefined) extensions['.ts'] = nodeOwnTs
    }
  }

  it('gives `cap sync android` exactly the settings it had before the iPhone app', () => {
    delete process.env.QRLOG_IOS_PROFILE
    const before = {
      appId: 'az.qrlog.app',
      appName: 'QRLog',
      webDir: 'dist',
      server: { url: 'https://app.qrlog.az', cleartext: false },
    }
    const config = load(cap('sync', 'android'))
    // Same content and the same key order: `cap sync` writes this object out as JSON.
    expect(JSON.stringify(config)).toBe(JSON.stringify(before))
  })

  it('refuses `cap sync` with no platform, and `cap sync ios` with no profile', () => {
    delete process.env.QRLOG_IOS_PROFILE
    expect(() => load(cap('sync'))).toThrow(/Name the platform/)
    expect(() => load(cap('sync', 'ios'))).toThrow(/QRLOG_IOS_PROFILE/)
  })

  /** Runs `load` from a folder of its own whose dist/ holds `stampText` (or no stamp at all). */
  function inFolderWithStamp(stampText: string | null, run: () => unknown): unknown {
    const folder = mkdtempSync(join(tmpdir(), 'qrlog-cap-config-'))
    mkdirSync(join(folder, 'dist'))
    if (stampText !== null) writeFileSync(join(folder, 'dist', 'qrlog-profile.json'), stampText)
    // capacitor.config.ts finds dist/ from the folder the command runs in, as the Capacitor command line does.
    const cwd = vi.spyOn(process, 'cwd').mockReturnValue(folder)
    try {
      return run()
    } finally {
      cwd.mockRestore()
      rmSync(folder, { recursive: true, force: true })
    }
  }

  it.each(['add', 'sync'])('cap %s ios uses the stamped identity without a server or native plugins', (command) => {
    for (const name of ['test', 'release'] as const) {
      process.env.QRLOG_IOS_PROFILE = name
      const config = inFolderWithStamp(stampFor(profileNamed(name)), () => load(cap(command, 'ios'))) as Record<string, unknown>
      expect(config).not.toHaveProperty('server')
      expect(JSON.stringify(config)).not.toContain('app.qrlog')
      expect(config).toEqual({
        appId: name === 'test' ? 'az.qrlog.app.dev' : 'az.qrlog.app',
        appName: name === 'test' ? 'QRLog Test' : 'QRLog',
        webDir: 'dist',
        ios: {
          contentInset: 'never',
          backgroundColor: name === 'test' ? '#77BDFF' : '#F8FAFC',
          webContentsDebuggingEnabled: false,
          includePlugins: [],
        },
        plugins: { SystemBars: { style: 'LIGHT' } },
      })
    }
  })

  it('refuses `cap sync ios` for a missing stamp, the other profile’s stamp, or one naming another API', () => {
    process.env.QRLOG_IOS_PROFILE = 'release'
    expect(() => inFolderWithStamp(null, () => load(cap('sync', 'ios')))).toThrow(/no qrlog-profile.json/)
    expect(() => inFolderWithStamp(stampFor(profileNamed('test')), () => load(cap('sync', 'ios'))))
      .toThrow(/built for "test", not for "release"/)
    const forged = JSON.stringify({ profile: 'release', apiOrigin: TEST_API })
    expect(() => inFolderWithStamp(forged, () => load(cap('sync', 'ios')))).toThrow(/names another API/)
  })
})
