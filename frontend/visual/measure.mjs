import { mkdirSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { inParallel, launch, openPanel, OUT, readArgs, SIZES, startServer, warmUp } from './lib.mjs'
import { choosePages } from './pages.mjs'

/**
 * Counts what a picture cannot prove: sideways scroll, small text, weak contrast, small touch targets, nameless buttons,
 * headings, and how far the page jumps while it loads. README.md explains how to read the numbers.
 */

/** Before the page's own code: the browser reports every jump of the layout, and we keep the worst movers. */
function watchLayoutShift() {
  window.__shift = { total: 0, moved: {} }
  const nameOf = (n) => (n?.nodeType === 1 ? n.tagName.toLowerCase() + (typeof n.className === 'string' && n.className ? `.${n.className.trim().split(/\s+/)[0]}` : '') : 'text')
  new PerformanceObserver((list) => {
    for (const e of list.getEntries()) {
      if (e.hadRecentInput) continue
      window.__shift.total += e.value
      for (const s of e.sources ?? []) window.__shift.moved[nameOf(s.node)] = (window.__shift.moved[nameOf(s.node)] ?? 0) + e.value
    }
  }).observe({ type: 'layout-shift', buffered: true })
}

/** Runs inside the page and returns plain numbers and short samples. Everything it needs is defined in here. */
function inspect({ touch }) {
  const root = document.documentElement
  const width = root.clientWidth
  const height = root.scrollHeight

  // ── names and visibility ──
  const label = (el) => {
    const own = el.id ? `#${el.id}` : typeof el.className === 'string' && el.className.trim() ? `.${el.className.trim().split(/\s+/).slice(0, 2).join('.')}` : ''
    return el.tagName.toLowerCase() + own
  }
  const words = (el) => (el.innerText ?? el.textContent ?? '').replace(/\s+/g, ' ').trim().slice(0, 40)
  const sample = (el, extra = {}) => ({ at: label(el), in: el.parentElement ? label(el.parentElement) : '', text: words(el), ...extra })

  /** Drawn, not see-through, not a screen-reader-only speck, and inside the document's width (a closed menu waits outside). */
  const visible = (el) => {
    if (!el.checkVisibility({ opacityProperty: true, visibilityProperty: true })) return false
    const r = el.getBoundingClientRect()
    return r.width > 1 && r.height > 1 && r.right > 0 && r.left < width && r.bottom + scrollY > 0 && r.top + scrollY < height
  }
  /** Inside a box that scrolls or cuts sideways the content is allowed to be wider than the screen. */
  const boxedIn = (el) => {
    for (let p = el.parentElement; p && p !== document.body; p = p.parentElement) if (getComputedStyle(p).overflowX !== 'visible') return true
    return false
  }

  // ── colours: a 1×1 canvas turns any CSS colour, oklch() included, into red-green-blue-alpha ──
  const canvas = document.createElement('canvas')
  canvas.width = canvas.height = 1
  const pen = canvas.getContext('2d', { willReadFrequently: true })
  const seen = new Map()
  const rgba = (css) => {
    if (!seen.has(css)) {
      pen.clearRect(0, 0, 1, 1)
      pen.fillStyle = css
      pen.fillRect(0, 0, 1, 1)
      const [r, g, b, a] = pen.getImageData(0, 0, 1, 1).data
      seen.set(css, [r, g, b, a / 255])
    }
    return seen.get(css)
  }
  const over = (top, under) => [0, 1, 2].map((i) => top[i] * top[3] + under[i] * (1 - top[3]))
  /** What is really behind the text: the see-through layers up the tree, painted over the first solid one. */
  const behind = (el) => {
    const layers = []
    for (let p = el; p; p = p.parentElement) {
      const s = getComputedStyle(p)
      if (s.backgroundImage !== 'none') return null // a gradient or a picture: a number would be a guess
      const c = rgba(s.backgroundColor)
      if (c[3] > 0) layers.push(c)
      if (c[3] === 1) break
    }
    return layers.reverse().reduce((under, layer) => over(layer, under), [255, 255, 255])
  }
  const light = (c) => { const [r, g, b] = c.map((v) => { const x = v / 255; return x <= 0.04045 ? x / 12.92 : ((x + 0.055) / 1.055) ** 2.4 }); return 0.2126 * r + 0.7152 * g + 0.0722 * b }
  const ratio = (a, b) => { const [hi, lo] = [light(a), light(b)].sort((x, y) => y - x); return (hi + 0.05) / (lo + 0.05) }
  /** Parents fade their children too. */
  const opacity = (el) => { let o = 1; for (let p = el; p; p = p.parentElement) o *= Number(getComputedStyle(p).opacity); return o }

  // ── text: size and contrast, one entry per element that holds words itself ──
  const small = []
  const weak = []
  let unmeasured = 0
  for (const el of document.body.querySelectorAll('*')) {
    const field = el.matches('input:not([type=checkbox], [type=radio], [type=range], [type=file], [type=color]), textarea, select')
    const speaks = field || [...el.childNodes].some((n) => n.nodeType === 3 && n.textContent.trim())
    if (!speaks || !visible(el) || el.closest('script, style, noscript, option')) continue
    const s = getComputedStyle(el)
    const px = Number.parseFloat(s.fontSize)
    if (px < 12) small.push(sample(el, { px: Math.round(px * 10) / 10 }))
    if (el.closest('[disabled], [aria-disabled=true]')) continue // the contrast rule leaves inactive controls out
    const back = behind(el)
    if (!back) { unmeasured++; continue }
    const empty = field && el.placeholder && !el.value
    const ink = rgba(empty ? getComputedStyle(el, '::placeholder').color : s.color)
    const r = ratio(over([...ink.slice(0, 3), ink[3] * opacity(el)], back), back)
    const large = px >= 24 || (px >= 18.66 && Number(s.fontWeight) >= 700)
    if (r < (large ? 3 : 4.5) - 0.005) weak.push(sample(el, { ratio: Math.round(r * 100) / 100, needs: large ? 3 : 4.5, ...(empty ? { text: `(placeholder) ${el.placeholder.slice(0, 30)}` } : {}) }))
  }

  // ── things to press ──
  const CONTROLS = 'a[href], button, input:not([type=hidden]), select, textarea, summary, [role=button], [role=tab], [role=switch], [role=checkbox], [role=menuitem], [role=option], [onclick], [tabindex]:not([tabindex="-1"])'
  const controls = [...document.body.querySelectorAll(CONTROLS)].filter((el) => visible(el) && !el.matches(':disabled'))
  /** The area a finger may hit: the label around a box, or the whole row when the row is itself the control. */
  const target = (el) => {
    const larger = el.closest('label') ?? (el.matches('input') ? el.labels?.[0] : null) ?? el.parentElement?.closest('button, a[href], [role=button]') ?? el
    return larger.getBoundingClientRect()
  }
  /** A small control may carry an unseen area around it (::before): ask the browser what a finger 21 px off the middle hits. */
  const isReached = (el) => {
    el.scrollIntoView({ block: 'center', inline: 'nearest', behavior: 'instant' })
    const r = el.getBoundingClientRect()
    const [x, y] = [r.left + r.width / 2, r.top + r.height / 2]
    return [[0, -21], [0, 21], [-21, 0], [21, 0]].every(([dx, dy]) => {
      const hit = document.elementFromPoint(x + dx, y + dy)
      return hit !== null && (el.closest('label, .q-search') ?? el).contains(hit)
    })
  }
  const tight = !touch ? [] : controls.filter((el) => {
    // A link inside a sentence is as tall as its line; the rule leaves it out.
    if (el.matches('a[href]') && getComputedStyle(el).display === 'inline' && words(el.parentElement).length > words(el).length + 5) return false
    const r = target(el)
    if (r.width >= 43.5 && r.height >= 43.5) return false
    // A row that opens as a whole.
    const row = el.closest('tr, li')
    return !(row && getComputedStyle(row).cursor === 'pointer') && !isReached(el)
  }).map((el) => { const r = target(el); return sample(el, { size: `${Math.round(r.width)}×${Math.round(r.height)}` }) })

  const nameless = controls.filter((el) => {
    if (el.closest('[aria-hidden=true]')) return false
    const byId = (el.getAttribute('aria-labelledby') ?? '').split(/\s+/).map((id) => document.getElementById(id)?.textContent ?? '').join('')
    const inner = el.matches('select, textarea, input') ? (el.matches('[type=submit], [type=button]') ? el.value : '') : `${el.textContent}${[...el.querySelectorAll('[aria-label], img[alt], svg title')].map((x) => x.getAttribute('aria-label') ?? x.getAttribute('alt') ?? x.textContent).join('')}`
    return ![el.getAttribute('aria-label'), byId, inner, [...(el.labels ?? [])].map((l) => l.textContent).join(''), el.title, el.placeholder].some((t) => t?.trim())
  }).map((el) => sample(el))

  // ── sideways: does the page scroll, and what sticks out ──
  const wide = [...document.body.querySelectorAll('*')].filter((el) => {
    const r = el.getBoundingClientRect()
    return r.right > width + 1 && r.left < width && visible(el) && getComputedStyle(el).position !== 'fixed' && !boxedIn(el)
  })
  // The outermost one is the cause; its children only follow.
  const out = wide.filter((el) => !wide.includes(el.parentElement)).map((el) => sample(el, { by: Math.round(el.getBoundingClientRect().right - width) }))

  const top = (list, key) => {
    // One line per kind of element: forty rows of the same table are one finding.
    const kinds = new Map()
    for (const x of list) { const k = `${x.in} > ${x.at}`; const have = kinds.get(k); kinds.set(k, have ? { ...have, times: have.times + 1, ...(key && x[key] < have[key] ? { [key]: x[key], text: x.text } : {}) } : { ...x, times: 1 }) }
    return [...kinds.values()].sort((a, b) => b.times - a.times)
  }
  return {
    overflow: { documentBy: Math.max(0, root.scrollWidth - width), count: out.length, samples: out.slice(0, 8) },
    smallText: { count: small.length, samples: top(small, 'px').slice(0, 10) },
    contrast: { count: weak.length, unmeasured, samples: top(weak, 'ratio').slice(0, 12) },
    touch: touch ? { count: tight.length, of: controls.length, samples: top(tight).slice(0, 12) } : null,
    nameless: { count: nameless.length, samples: top(nameless).slice(0, 10) },
    h1: { count: [...document.querySelectorAll('h1')].filter(visible).length, texts: [...document.querySelectorAll('h1')].filter(visible).map(words) },
    layoutShift: { total: Math.round(window.__shift.total * 1000) / 1000, moved: Object.entries(window.__shift.moved).sort((a, b) => b[1] - a[1]).slice(0, 4).map(([at, by]) => `${at} ${by.toFixed(3)}`) },
  }
}

const args = readArgs(process.argv.slice(2), { pages: 'all', sizes: 'desktop,phone', theme: 'light', lang: 'az', locale: 'az-AZ', scenario: 'normal', role: 'admin', out: 'measure', name: '', jobs: '3', full: false })
const pages = choosePages(args.pages)
const sizes = args.sizes.split(',')
for (const s of sizes) if (!SIZES[s]) throw new Error(`No size «${s}». Known: ${Object.keys(SIZES).join(', ')}`)

const server = await startServer()
const browser = await launch()
if (!server.reused) await warmUp(browser)
const results = await inParallel(pages.flatMap((page) => sizes.map((size) => ({ page, size }))), Number(args.jobs), async ({ page: target, size }) => {
  const p = await openPanel({ browser, role: target.role ?? args.role, scenario: args.scenario, theme: args.theme, lang: args.lang, locale: args.locale, viewport: size, signedIn: target.signedIn !== false })
  try {
    await p.page.addInitScript(watchLayoutShift)
    await p.visit(target)
    const found = await p.page.evaluate(inspect, { touch: SIZES[size].hasTouch === true })
    return { page: target.key, size, theme: args.theme, lang: args.lang, scenario: args.scenario, role: target.role ?? args.role, ...found, pageErrors: p.log.pageErrors }
  } catch (e) {
    return { page: target.key, size, theme: args.theme, lang: args.lang, pageErrors: [...p.log.pageErrors, `measure: ${e.message}`] }
  } finally { await p.close() }
})
await browser.close()
server.stop()

const folder = path.join(OUT, args.out)
mkdirSync(folder, { recursive: true })
const file = path.join(folder, `${args.name || 'measure'}.${args.theme}.${args.lang}${args.scenario === 'normal' ? '' : `.${args.scenario}`}.json`)
writeFileSync(file, `${JSON.stringify(results, null, 1)}\n`)

// A short table; the samples are in the file (or here with --full).
console.log('page                 size     overflow  out  <12px  contrast  touch<44  nameless  h1  shift')
for (const r of results) {
  if (!r.h1) { console.log(`${r.page.padEnd(20)} ${r.size.padEnd(8)} FAILED: ${r.pageErrors[0]}`); continue }
  const cell = (v, w) => String(v).padStart(w)
  console.log(`${r.page.padEnd(20)} ${r.size.padEnd(8)}${cell(r.overflow.documentBy, 9)}${cell(r.overflow.count, 5)}${cell(r.smallText.count, 7)}${cell(r.contrast.count, 10)}${cell(r.touch ? r.touch.count : '–', 10)}${cell(r.nameless.count, 10)}${cell(r.h1.count, 4)}${cell(r.layoutShift.total.toFixed(3), 7)}`)
  if (args.full) for (const key of ['overflow', 'smallText', 'contrast', 'touch', 'nameless']) for (const s of r[key]?.samples ?? []) console.log(`    ${key}: ${JSON.stringify(s)}`)
}
console.log(`\nDetails: ${file}`)
process.exitCode = results.some((r) => r.pageErrors.length) ? 1 : 0
