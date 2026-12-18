// Builds the web files for the iPhone app, for one profile:
//
//   node scripts/build-ios.mjs test       → dist/ that talks to the test API only
//   node scripts/build-ios.mjs release    → dist/ that talks to the production API only
//
// It runs the same three steps as `npm run build` (build id, type check, Vite), but with a clean environment:
// every VITE_ setting of this terminal or CI job is dropped, and the API address is taken from
// scripts/ios-profiles.json. vite.config.ts checks the result again (it does not trust this script) and, if it
// is clean, stamps dist/ with the profile. `QRLOG_IOS_PROFILE=<same profile> npx cap sync ios` then copies it
// into the iPhone project; capacitor.config.ts refuses to if the stamp does not match.
//
// Never open an iPhone build in a browser: the page would start calling its API for real.
import { spawnSync } from 'node:child_process'
import { readFileSync, rmSync } from 'node:fs'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'

const frontendDir = fileURLToPath(new URL('..', import.meta.url))
const profiles = JSON.parse(readFileSync(new URL('./ios-profiles.json', import.meta.url), 'utf8'))

const name = process.argv[2]
if (process.argv.length !== 3 || !Object.hasOwn(profiles, name)) {
  console.error(`Usage: node scripts/build-ios.mjs <${Object.keys(profiles).join('|')}>`)
  process.exit(2)
}

// Start from this process's environment, minus anything that could change what goes into the app. The names
// are compared in capitals because Windows does not tell `vite_api_url` from `VITE_API_URL`.
const env = Object.fromEntries(
  Object.entries(process.env).filter(([key]) => {
    const upper = key.toUpperCase()
    return !upper.startsWith('VITE_') && upper !== 'QRLOG_IOS_PROFILE' && upper !== 'NODE_ENV'
  }),
)
env.QRLOG_IOS_PROFILE = name
env.VITE_API_URL = profiles[name].apiOrigin
// A NODE_ENV of the terminal (development, test) would pack React's development build into the app. The Vite
// check refuses anything but a production build; this makes sure that is what it gets.
env.NODE_ENV = 'production'

/** Runs a Node script from the frontend folder; stops this build with the same exit code if it fails. */
function run(script, args) {
  const result = spawnSync(process.execPath, [script, ...args], { cwd: frontendDir, env, stdio: 'inherit' })
  if (result.status !== 0) {
    console.error(`\n${script} failed: the ${name} iPhone build was not made.`)
    process.exit(result.status ?? 1)
  }
}

// The stamp of an earlier build goes first. If the type check below fails, dist/ still holds the earlier files,
// and without their stamp `npx cap sync ios` refuses them instead of copying them in as if they were this build.
rmSync(join(frontendDir, 'dist', 'qrlog-profile.json'), { force: true })

run('scripts/version.mjs', [])
run('node_modules/typescript/bin/tsc', ['--noEmit'])
run('node_modules/vite/bin/vite.js', ['build'])

console.log(`\nThe ${name} iPhone build is in dist/ (API: ${profiles[name].apiOrigin}).`)
console.log(`Next, on the Mac: QRLOG_IOS_PROFILE=${name} npx cap sync ios`)
