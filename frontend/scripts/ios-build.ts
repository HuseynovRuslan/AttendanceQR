/**
 * Safety checks for the iPhone app's build.
 *
 * The web site and the Android app load their pages from the live server. The iPhone app is different: its
 * pages are built once and packed inside the app, together with the address of the one API it will ever talk
 * to. There are two kinds of iPhone build, called profiles (scripts/ios-profiles.json):
 *
 *   test    → talks to the test API only. Testers use it through TestFlight.
 *   release → talks to the production API only. This is what goes to the App Store.
 *
 * A test build that talked to production would write test check-ins into real companies' records, and a
 * shipped app cannot be fixed by a deploy. So the profile is checked three times, by three files:
 *
 *   1. scripts/build-ios.mjs builds with a clean environment: no leftover VITE_ setting from a terminal or a
 *      CI job, and the API address taken from the profile file.
 *   2. The Vite build does not trust step 1 (scripts/ios-vite-plugin.ts, added in vite.config.ts). It refuses a
 *      build whose API address or settings do not match the profile, checks the finished files, and then writes
 *      a stamp (dist/qrlog-profile.json).
 *   3. capacitor.config.ts refuses to copy dist/ into the iPhone project unless the stamp matches the
 *      profile asked for.
 *
 * The checks live here, as plain functions, so the tests can call them directly (scripts/ios-build.test.ts).
 */
import type { CapacitorConfig } from '@capacitor/cli'
import profiles from './ios-profiles.json'

/** The environment variable that names the profile, for both the build and `cap sync ios`. */
export const PROFILE_ENV = 'QRLOG_IOS_PROFILE'

/** The stamp written into dist/ by a checked iPhone build. */
export const STAMP_FILE = 'qrlog-profile.json'

export type ProfileName = 'test' | 'release'

export interface Profile {
  name: ProfileName
  /** The only API this build may call, written exactly as VITE_API_URL must be. */
  apiOrigin: string
  /** The App Store identity the finished app must carry (checked later, on the Mac build machine). */
  bundleId: string
}

type Env = Record<string, string | undefined>

/** The profile called `name`. Anything else, an empty name included, is an error. */
export function profileNamed(name: string | undefined): Profile {
  if (name === 'test' || name === 'release') return { name, ...profiles[name] }
  throw new Error(`${PROFILE_ENV} must be "test" or "release", but it is ${JSON.stringify(name ?? '')}.`)
}

/**
 * Checks the settings an iPhone build is about to use. Called by the Vite plugin (scripts/ios-vite-plugin.ts), twice: once with the shell's
 * environment before Vite starts, and once with the settings Vite actually resolved.
 *
 * Returns null when no profile is asked for: that is a web or Android build, and nothing changes for it.
 */
export function checkBuildEnv(env: Env): Profile | null {
  if (env[PROFILE_ENV] === undefined) return null
  const profile = profileNamed(env[PROFILE_ENV])

  // Only the API address may come in from outside. Any other VITE_ setting is refused, because each one
  // changes what goes into the app: VITE_PROTOTYPES=on, for example, would pack the design prototypes in.
  const stray = Object.keys(env).filter((key) => key.toUpperCase().startsWith('VITE_') && key !== 'VITE_API_URL')
  if (stray.length > 0) {
    throw new Error(`An iPhone build takes no VITE_ setting except VITE_API_URL. Remove: ${stray.join(', ')}.`)
  }

  // An exact match, not "looks like ours": a slash, http instead of https, or the other profile's server
  // are all refused.
  if (env.VITE_API_URL !== profile.apiOrigin) {
    throw new Error(
      `The ${profile.name} iPhone build must use VITE_API_URL=${profile.apiOrigin}, ` +
        `but it is ${JSON.stringify(env.VITE_API_URL ?? '')}.`,
    )
  }
  return profile
}

/** Text that must never appear in the files of an iPhone build for `profile`. */
export function forbiddenText(profile: Profile): string[] {
  const other = profile.name === 'test' ? profiles.release : profiles.test
  return [
    other.apiOrigin, // the other profile's server
    'localhost:5103', // the developer's own API, the fallback in src/api/client.ts
    '-----BEGIN', // the first line of a private key or certificate
  ]
}

/**
 * Names of files that hold keys, certificates, signing profiles or private settings. None of them belongs in an
 * app, whatever folder it was copied into: a file in public/ goes into dist/ and from there into the app as it is.
 */
const SECRET_FILE_NAME =
  /\.(p8|p12|pfx|pem|key|cer|crt|der|mobileprovision|provisionprofile|keystore|jks)$|^\.env|^authkey_|^id_(rsa|ecdsa|ed25519)|^\.npmrc$|^\.netrc$/i

/** Text that looks like a key or a signed token. Checked in every file, images and fonts included. */
const SECRET_TEXT: [string, RegExp][] = [
  ['a private key', /PRIVATE KEY/],
  ['an AWS access key', /AKIA[0-9A-Z]{16}/],
  ['a Google API key', /AIza[0-9A-Za-z_-]{35}/],
  ['a signed token (JWT)', /eyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\./],
  ['a GitHub token', /gh[pousr]_[A-Za-z0-9]{36}/],
]

/**
 * A folder on the machine that built it: a Windows user folder, a Mac user folder (a CI runner's or a
 * developer's), or a Linux home. Its presence means something was baked in that should not have been.
 */
const BUILD_MACHINE_PATH = /[A-Za-z]:[\\/]+Users[\\/]|\/Users\/[A-Za-z0-9._-]+\/|\/home\/[A-Za-z0-9._-]+\//

/**
 * Looks through the finished build for things that must not be in it. Returns one line per problem, so a
 * failed build says exactly which file and what was found. An empty list means the build is clean.
 *
 * `path` is relative to dist/, with forward slashes. `text` is the file's content; scripts/ios-vite-plugin.ts reads
 * a file that is not text one character per byte, so the same checks see inside it.
 */
export function findProblems(files: { path: string; text: string }[], profile: Profile): string[] {
  const problems: string[] = []
  for (const file of files) {
    const name = file.path.split('/').pop() ?? file.path
    if (SECRET_FILE_NAME.test(name)) problems.push(`${file.path}: a key, certificate or settings file is in the build`)
    // A design prototype is a chunk named after its entry, e.g. assets/ProtoApp-1a2b3c.js (see App.tsx).
    if (/(^|\/)ProtoApp[-.]/.test(file.path)) problems.push(`${file.path}: a design prototype is in the build`)
    // Match the complete identifier. The test ID starts with the same characters.
    if (profile.name === 'test' && /az\.qrlog\.app(?!\.dev\b)/.test(file.text)) {
      problems.push(`${file.path}: production bundle ID in test build`)
    }
    for (const text of forbiddenText(profile)) {
      if (file.text.includes(text)) problems.push(`${file.path}: contains ${text}`)
    }
    for (const [what, pattern] of SECRET_TEXT) {
      if (pattern.test(file.text)) problems.push(`${file.path}: contains ${what}`)
    }
    if (BUILD_MACHINE_PATH.test(file.text)) problems.push(`${file.path}: contains a path from the build machine`)
  }
  return problems
}

/**
 * The page opens its connection to the API early (the preconnect link vite.config.ts adds). In an iPhone
 * build that link must exist and point at this profile's API, and nowhere else.
 */
export function checkPreconnect(indexHtml: string, profile: Profile): string[] {
  const links = indexHtml.match(/<link\b[^>]*\brel="preconnect"[^>]*>/g) ?? []
  const hrefs = links.map((link) => /\bhref="([^"]*)"/.exec(link)?.[1] ?? '')
  if (hrefs.length === 0) return [`index.html: no preconnect to ${profile.apiOrigin}`]
  return hrefs.filter((href) => href !== profile.apiOrigin).map((href) => `index.html: preconnect to ${href}`)
}

/** What the stamp says. Only the fields capacitor.config.ts compares. */
export function stampFor(profile: Profile): string {
  return `${JSON.stringify({ profile: profile.name, apiOrigin: profile.apiOrigin })}\n`
}

// --- Choosing the platform's settings for the Capacitor command line (capacitor.config.ts) ---

/** The commands that copy or build something for one platform, and so must name it. */
const NEEDS_PLATFORM = new Set(['sync', 'copy', 'update', 'add', 'run', 'build', 'open'])

/**
 * Which platform the running Capacitor command is for, read from its command line.
 *
 * `npx cap sync` with no platform would sync both, and would hand the iPhone project the Android settings
 * (the live server address) by mistake, so for the commands above a missing platform is an error.
 * Other commands (`cap ls`, `cap doctor`, the tool's own background helper) read the settings too; for them
 * nothing changes and they get the Android settings, as they always have.
 */
export function cliPlatform(argv: readonly string[]): 'android' | 'ios' | null {
  const args = argv.slice(2).map((arg) => arg.toLowerCase())
  const ios = args.includes('ios')
  const android = args.includes('android')
  if (ios && android) throw new Error('Run Capacitor for one platform at a time: android or ios, not both.')
  if (ios) return 'ios'
  if (android) return 'android'

  const command = args.find((arg) => !arg.startsWith('-'))
  if (command !== undefined && NEEDS_PLATFORM.has(command)) {
    throw new Error(`Name the platform: "npx cap ${command} android" or "npx cap ${command} ios".`)
  }
  return null
}

/**
 * The settings for the platform being built.
 *
 * Android gets its settings exactly as they were before the iPhone app existed. iOS gets its own, but only
 * when a profile is named and dist/ was built and stamped for that same profile.
 */
export function pickPlatformConfig(options: {
  argv: readonly string[]
  env: Env
  android: CapacitorConfig
  ios: (profile: Profile) => CapacitorConfig
  /** The stamp's text, or null when dist/ has none. */
  readStamp: () => string | null
}): CapacitorConfig {
  if (cliPlatform(options.argv) !== 'ios') return options.android

  const profile = profileNamed(options.env[PROFILE_ENV])
  const howToBuild = `Build it first: node scripts/build-ios.mjs ${profile.name}`

  const text = options.readStamp()
  if (text === null) throw new Error(`dist/ was not built for the iPhone (no ${STAMP_FILE}). ${howToBuild}`)

  type Stamp = { profile?: unknown; apiOrigin?: unknown } | null
  let stamp: Stamp
  try {
    stamp = JSON.parse(text) as Stamp
  } catch {
    stamp = null
  }
  if (stamp?.profile !== profile.name) {
    throw new Error(
      `dist/ was built for ${JSON.stringify(stamp?.profile ?? 'an unknown profile')}, not for ` +
        `"${profile.name}". ${howToBuild}`,
    )
  }
  if (stamp.apiOrigin !== profile.apiOrigin) {
    throw new Error(`dist/ is stamped "${profile.name}" but names another API than ${profile.apiOrigin}. ${howToBuild}`)
  }
  return options.ios(profile)
}
