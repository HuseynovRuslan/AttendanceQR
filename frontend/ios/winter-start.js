// Inlined into the iOS test index only. React's first commit replaces this child,
// including its styles. No overlay, network dependency or minimum display time.
;(() => {
  const root = document.getElementById('root')
  const bridge = window.Capacitor
  if (!root || root.hasChildNodes() || !bridge?.isNativePlatform?.() || bridge.getPlatform?.() !== 'ios') return
  if (location.pathname !== '/' || document.visibilityState === 'hidden') return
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
  style.textContent = `
    #qrlog-winter {
      position: fixed; inset: 0; overflow: hidden; background: #77BDFF;
      pointer-events: none; user-select: none;
    }
    #qrlog-winter img { width: 100%; height: 100%; object-fit: cover; object-position: center; }
    #qrlog-winter .scene { position: absolute; inset: 0; }
    #qrlog-winter .snow { display: none; }
    @media (prefers-reduced-motion: no-preference) {
      #qrlog-winter .scene {
        animation: winter-light .35s cubic-bezier(0,0,.58,1) .23s both;
      }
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
  const dismiss = () => sky.remove()
  art.onerror = dismiss
  // A failed entry module must not leave what looks like a permanent loading screen.
  const events = new AbortController()
  const options = { signal: events.signal, capture: true }
  window.addEventListener('error', dismiss, options)
  window.addEventListener('unhandledrejection', dismiss, options)
  window.addEventListener('pagehide', dismiss, options)
  document.addEventListener('visibilitychange', dismiss, options)
  const observer = new MutationObserver(() => {
    if (!sky.isConnected) {
      events.abort()
      observer.disconnect()
    }
  })
  observer.observe(root, { childList: true })
  art.src = '/QRLog-Winter-Intro.png'
  root.append(sky)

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
