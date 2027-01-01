const IS_MAC = typeof navigator !== 'undefined' && /Mac|iPhone|iPad/.test(navigator.platform || navigator.userAgent)

/** A shortcut as it is written on this computer's own keyboard: «⌘K» on a Mac, «Ctrl K» everywhere else. */
export function keyHint(letter: string): string {
  return IS_MAC ? `⌘${letter}` : `Ctrl ${letter}`
}
