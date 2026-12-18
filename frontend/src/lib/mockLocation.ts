/**
 * «Is a mock-location app feeding this phone its position?» — asked of the Android app, never of a browser.
 *
 * Audit 03.12.2026, P1-6: the poster's photo is enough to scan from home, and the one thing left in the way is the
 * position the phone reports — which a «Fake GPS» app sets to anything. The owner's answer (04.12.2026): «Saxta GPS-i
 * tut (Android)». A web page cannot see it; Android can: every position a mock-location app supplies carries a flag
 * (Location.isMock), and the app's MockLocation plugin reads it off the phone's newest known position. The answer
 * goes with the scan and the admin sees it; the scan is never refused over it — like the face check, it flags.
 *
 * The plugin never ASKS for anything. In this app a location question and a camera question at the same time crash it
 * (they share one permission listener), so it only reads what the location permission already allows, and says
 * «unknown» when that is nothing. Unknown is also the answer from a browser and from an app built before this existed.
 */
import { registerPlugin } from '@capacitor/core'
import { isIosApp, isNativeApp } from './host'

interface MockLocationPlugin {
  check(): Promise<{ mock: boolean | null }>
}

const MockLocation = registerPlugin<MockLocationPlugin>('MockLocation')

/** How long the answer may take. It is one local read on the phone; a slow one is «unknown», never a wait. */
const ANSWER_MS = 400

/** true: a mock-location app supplied the newest position. false: it did not. null: nobody can say. */
export async function mockLocationNow(): Promise<boolean | null> {
  // The MockLocation plugin exists only in the Android app. On iOS there is nothing to ask, so the
  // answer is «unknown» at once rather than a «not implemented» rejection on every scan.
  if (!isNativeApp() || isIosApp()) return null
  try {
    const answer = await Promise.race([
      MockLocation.check(),
      new Promise<null>((resolve) => setTimeout(() => resolve(null), ANSWER_MS)),
    ])
    return typeof answer?.mock === 'boolean' ? answer.mock : null
  } catch {
    // An app built before 04.12.2026 has no such plugin: «not implemented».
    return null
  }
}
