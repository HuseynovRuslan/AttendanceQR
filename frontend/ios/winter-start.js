// Inlined into the iOS test index only. It covers the app for a moment after a cold start, while React draws
// underneath. The app is never held back by it: a failed start removes it at once, and nobody waits past LIMIT_MS.
;(() => {
  const SHOW_MS = 1500 // How long the picture stays once it is there. The owner's choice, 23.12.2026.
  const LIMIT_MS = 4000 // From the start of this script, whatever has or has not loaded.
  const FADE_MS = 200

  const root = document.getElementById('root')
  const bridge = window.Capacitor
  if (!root || root.hasChildNodes() || !bridge?.isNativePlatform?.() || bridge.getPlatform?.() !== 'ios') return
  // Capacitor opens "capacitor://localhost". Such an address has no "/" at its end, so the path is empty.
  if (location.pathname !== '' && location.pathname !== '/') return
  const navigation = performance.getEntriesByType?.('navigation')[0]
  if (navigation && navigation.type !== 'navigate') return

  const sky = document.createElement('div')
  sky.id = 'qrlog-winter'
  sky.setAttribute('aria-hidden', 'true')
  const art = document.createElement('img')
  art.alt = ''
  art.decoding = 'async'
  art.draggable = false
  const style = document.createElement('style')
  // It takes the touches too: a tap must not land on a button that nobody can see yet.
  style.textContent = `
    #qrlog-winter {
      position: fixed; inset: 0; z-index: 2147483647; overflow: hidden; background: #77BDFF;
      -webkit-user-select: none; user-select: none;
    }
    #qrlog-winter img { width: 100%; height: 100%; object-fit: cover; object-position: center; }
    #qrlog-winter .scene { position: absolute; inset: 0; }
    #qrlog-winter .snow { display: none; }
    @media (prefers-reduced-motion: no-preference) {
      #qrlog-winter { transition: opacity ${FADE_MS}ms linear; }
      #qrlog-winter.leaving { opacity: 0; pointer-events: none; }
      #qrlog-winter .scene.ready { animation: winter-light .35s cubic-bezier(0,0,.58,1) both; }
      #qrlog-winter .snow {
        position: absolute; display: block; width: var(--size); height: var(--size);
        animation: winter-fall var(--period) linear var(--phase) infinite;
      }
      #qrlog-winter i { background: white; border-radius: 50%; box-shadow: 0 0 4px #d3eeff; }
      #qrlog-winter svg { filter: drop-shadow(0 1px 2px #188fe577); animation-timing-function: cubic-bezier(.42,0,.58,1); }
    }
    @keyframes winter-light { from { opacity: 0 } to { opacity: 1 } }
    @keyframes winter-fall {
      0% { opacity: 0; transform: translate(0,-5vw) }
      28%,70% { opacity: var(--peak) }
      100% { opacity: 0; transform: translate(var(--drift),16vw) rotate(35deg) }
    }
  `
  const scene = document.createElement('div')
  scene.className = 'scene'
  scene.append(art)
  sky.append(style, scene)

  const events = new AbortController()
  const timers = []
  const observer = new MutationObserver(() => leaveWhenReady())
  let loaded = false
  let clock = false // Its time is running.
  let shown = false // Its time is over.

  /** At once, for a failed start and for an app that went to the background. */
  function remove() {
    timers.forEach(clearTimeout)
    events.abort()
    observer.disconnect()
    sky.remove()
  }
  function leaveWhenReady() {
    if (!shown || !root.hasChildNodes()) return
    observer.disconnect()
    sky.classList.add('leaving')
    timers.push(setTimeout(remove, FADE_MS))
  }
  /** The time runs only while somebody can see the picture. At launch the page may still count as hidden. */
  function startClock() {
    if (!loaded || clock || document.visibilityState === 'hidden') return
    clock = true
    scene.classList.add('ready')
    timers.push(setTimeout(() => { shown = true; leaveWhenReady() }, SHOW_MS))
  }

  const options = { signal: events.signal, capture: true }
  // Nothing drawn yet and something broke: show what is there instead of an endless picture. Once the app has
  // drawn, a missing photo or a refused request is its own business.
  const failed = () => { if (!root.hasChildNodes()) remove() }
  window.addEventListener('error', failed, options)
  window.addEventListener('unhandledrejection', failed, options)
  window.addEventListener('pagehide', remove, options)
  let seen = document.visibilityState !== 'hidden'
  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState !== 'hidden') { seen = true; startClock() } else if (seen) remove()
  }, options)

  art.onload = () => { loaded = true; startClock() }
  art.onerror = remove
  observer.observe(root, { childList: true })
  timers.push(setTimeout(remove, LIMIT_MS))
  art.src = '/QRLog-Winter-Intro.png'
  document.body.append(sky)

  // All distances in the reference are relative to the display width.
  const arms = Array.from({ length: 6 }, (_, i) =>
    `<path transform="rotate(${60 * i})" d="M0 0V-11 M-3 -8L0 -5L3 -8 M-1.9 -10L0 -8L1.9 -10 M0 -3L2.6 -1.5"/>`
  ).join('')
  function flake(x, y, size, peak, period, phase, drift, crystal) {
    const css = `left:${x}%;top:${y}%;--size:${size}vw;--peak:${peak};--period:${period}s;--phase:-${phase}s;--drift:${drift}vw`
    return crystal
      ? `<svg class="snow" style="${css}" viewBox="-12 -12 24 24" fill="none" stroke="white" stroke-width="1.35" stroke-linecap="round" stroke-linejoin="round">${arms}</svg>`
      : `<i class="snow" style="${css}"></i>`
  }
  const crystals = [[38, 8, 3.7], [79, 24, 4.3], [21, 29, 3], [12, 63, 4.4], [55, 78, 3.8], [85, 81, 3.1]]
  const snow = crystals.map(([x, y, size], i) =>
    flake(x, y, size, .85, 6 + i % 4, 1 + i * .83, i % 2 ? 3 : -3, true))
  for (let i = 0; i < 20; i++) {
    const y = (i * 37) % 88
    snow.push(flake((i * 43) % 99, y > 30 && y < 62 ? y - 25 : y, .36 + i % 6 * .118,
      .38 + i % 4 * .15, 4 + i % 6, i * .73, i % 5 - 2, false))
  }
  scene.insertAdjacentHTML('beforeend', snow.join(''))
})()
