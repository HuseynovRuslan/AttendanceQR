import { mkdirSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { inParallel, launch, openPanel, OUT, readArgs, SIZES, startServer, warmUp } from './lib.mjs'
import { choosePages, PANEL_PAGES } from './pages.mjs'

/** Before and after a change of the typeface: what is cut off, what breaks into two lines, what sticks out sideways. */

function inspect() {
  const width = document.documentElement.clientWidth
  const nameOf = (el) => el.tagName.toLowerCase() + (typeof el.className === 'string' && el.className.trim() ? `.${el.className.trim().split(/\s+/).slice(0, 2).join('.')}` : '')
  const words = (el) => (el.innerText ?? '').replace(/\s+/g, ' ').trim().slice(0, 50)
  const shown = (el) => { const r = el.getBoundingClientRect(); return el.checkVisibility({ opacityProperty: true, visibilityProperty: true }) && r.width > 1 && r.height > 1 && r.right > 0 && r.left < width && !el.closest('[inert]') }
  const cut = [], broken = []
  for (const el of document.querySelectorAll('#root *, body > div:not(#root) *')) {
    if (!shown(el)) continue
    const s = getComputedStyle(el)
    const speaks = [...el.childNodes].some((n) => n.nodeType === 3 && n.textContent.trim())
    if (speaks && s.overflowX !== 'visible' && s.overflowX !== 'auto' && s.overflowX !== 'scroll' && el.scrollWidth > el.clientWidth + 1) cut.push(`${nameOf(el)} «${words(el)}»`)
    if (el.matches('select') && el.selectedOptions[0]) {
      const pen = document.createElement('canvas').getContext('2d'); pen.font = `${s.fontWeight} ${s.fontSize} ${s.fontFamily}`
      if (pen.measureText(el.selectedOptions[0].text).width > el.clientWidth - parseFloat(s.paddingLeft) - parseFloat(s.paddingRight) + 1) cut.push(`${nameOf(el)} «${el.selectedOptions[0].text}»`)
    }
    if (speaks && el.matches('button, a.btn, .badge, .bdg, th, .nav-label, .topbar-title, .lux-pill-l, .lux-pill-n, label, .att-kpi-l, h1, h2, h3')) {
      // Only the letters: an icon beside them stands a little higher and is no second line.
      const range = document.createRange(), tops = []
      const walk = document.createTreeWalker(el, NodeFilter.SHOW_TEXT)
      while (walk.nextNode()) { range.selectNodeContents(walk.currentNode); tops.push(...[...range.getClientRects()].filter((r) => r.width > 1).map((r) => r.top + r.height / 2)) }
      if (tops.length && Math.max(...tops) - Math.min(...tops) > parseFloat(s.fontSize) * 0.9) broken.push(`${nameOf(el)} «${words(el)}»`)
    }
  }
  const fonts = {}
  for (const el of document.querySelectorAll('body *')) if (shown(el) && [...el.childNodes].some((n) => n.nodeType === 3 && n.textContent.trim())) { const f = getComputedStyle(el).fontFamily.split(',')[0].replace(/['"]/g, ''); fonts[f] = (fonts[f] ?? 0) + 1 }
  return { sideways: Math.max(0, document.documentElement.scrollWidth - width), cut, broken, fonts, height: document.documentElement.scrollHeight }
}

const args = readArgs(process.argv.slice(2), { pages: 'all', sizes: 'desktop,wide,phone', name: 'clip', jobs: '3', narrow: false, old: false })
const pages = args.pages === 'all' ? PANEL_PAGES.filter((p) => p.key !== 'settings' || !args.old) : choosePages(args.pages)
const server = await startServer()
const browser = await launch()
if (!server.reused) await warmUp(browser)
const results = await inParallel(pages.flatMap((page) => args.sizes.split(',').map((size) => ({ page, size }))), Number(args.jobs), async ({ page: target, size }) => {
  if (!SIZES[size]) throw new Error(size)
  const p = await openPanel({ browser, role: target.role ?? 'admin', viewport: size, signedIn: target.signedIn !== false })
  try {
    if (args.narrow) await p.context.addInitScript(() => localStorage.setItem('qrlog.panel.menu', JSON.stringify({ narrow: true, folded: [] })))
    await p.visit(target)
    return { key: `${target.key}@${size}`, ...(await p.page.evaluate(inspect)), errors: [...p.log.pageErrors, ...p.log.consoleErrors] }
  } catch (e) { return { key: `${target.key}@${size}`, errors: [String(e)] } } finally { await p.close() }
})
await browser.close(); server.stop()
mkdirSync(OUT, { recursive: true })
writeFileSync(path.join(OUT, `${args.name}.json`), JSON.stringify(results, null, 1))
const sum = (k) => results.reduce((n, r) => n + (r[k]?.length ?? 0), 0)
console.log(`${results.length} views · cut ${sum('cut')} · broken ${sum('broken')} · sideways ${results.filter((r) => r.sideways > 0).map((r) => `${r.key}+${r.sideways}`).join(' ') || 'none'} · errors ${sum('errors')}`)
for (const r of results.filter((x) => x.errors.length)) console.log(r.key, r.errors.slice(0, 2).join(' | ').slice(0, 300))
