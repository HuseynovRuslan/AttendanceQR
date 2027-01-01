import { launch, openPanel, startServer, warmUp, APP } from './lib.mjs'
const server = await startServer(); const browser = await launch(); if (!server.reused) await warmUp(browser)
const say = (k, v) => console.log(k, JSON.stringify(v))
const jobs = [
  async () => { // pill hover sign, scroll thumb, picker cut, sparkline dot
    const p = await openPanel({ browser, viewport: 'wide' }); await p.visit('/admin/dashboard')
    say('page width', await p.page.evaluate(() => { const l = document.querySelector('.lux').getBoundingClientRect(), c = document.querySelector('.content').getBoundingClientRect(); return { lux: Math.round(l.width), content: Math.round(c.width) } }))
    await p.page.hover('.lux-pill:not(.static)')
    say('pill sign on hover', await p.page.evaluate(() => [...getComputedStyle(document.querySelector('.lux-pill:not(.static)'), '::after').content].map((c) => c + ' U+' + c.codePointAt(0).toString(16))))
    say('dot of the line', await p.page.evaluate(() => { const c = document.querySelector('.lux-spark circle')?.getBoundingClientRect(); return c && [Math.round(c.width), Math.round(c.height)] }))
    await p.page.click('.lux-chip:nth-of-type(3)'); await p.page.click('.lux-panel .inp:has(svg)')
    say('date list cut off', await p.page.evaluate(() => { const list = document.querySelector('.dropdown-item').parentElement.getBoundingClientRect(), box = document.querySelector('.dropdown-item').closest('.lux-panel').getBoundingClientRect(); return { listBottom: Math.round(list.bottom), cardBottom: Math.round(box.bottom), hits: [...document.querySelectorAll('.lux-panel .dropdown-item')].map((b) => { b.scrollIntoView({ block: 'center' }); const r = b.getBoundingClientRect(); return document.elementFromPoint(r.left + 20, r.top + r.height / 2) === b }) } }))
    await p.close() },
  async () => { // support strip
    const p = await openPanel({ browser })
    await p.context.addInitScript(() => { for (const s of [localStorage, sessionStorage]) s.setItem('attendanceqr.impersonation', JSON.stringify({ tenantName: 'Sınaq', adminName: 'Sınaq', backupToken: 'x' })) })
    await p.visit('/admin/dashboard')
    say('support strip', await p.page.evaluate(() => ({ strip: getComputedStyle(document.documentElement).getPropertyValue('--imp-h'), menuTop: document.querySelector('.sidebar').getBoundingClientRect().top, banner: !!document.querySelector('[role=alert]') })))
    await p.close() },
  async () => { // first visit of a page: does the menu stay
    const p = await openPanel({ browser }); await p.visit('/admin/dashboard')
    await p.page.evaluate(() => { document.querySelector('.sidebar-nav').scrollTop = 200 })
    await p.context.route(/PayrollPage|LocationsPage/, async (r) => { await new Promise((d) => setTimeout(d, 700)); await r.fallback() })
    await p.page.evaluate(() => { document.querySelector('a[href="/admin/locations"]').click() })
    await p.page.waitForTimeout(300)
    say('menu while a page loads', await p.page.evaluate(() => ({ visible: document.querySelector('.sidebar')?.checkVisibility() ?? false, scroll: document.querySelector('.sidebar-nav')?.scrollTop })))
    await p.settle(); say('menu scroll after', await p.page.evaluate(() => document.querySelector('.sidebar-nav').scrollTop)); await p.close() },
  async () => { // phone
    const p = await openPanel({ browser, viewport: 'phone' })
    for (const page of ['dashboard', 'positions', 'access', 'employees']) { await p.visit('/admin/' + page)
      say(`phone ${page} sticks out`, await p.page.evaluate(() => { const w = 390; const out = [...document.querySelectorAll('#root *')].filter((e) => { const r = e.getBoundingClientRect(); return r.right > w + 1 && r.left < w && e.checkVisibility() && ![...(function * () { for (let q = e.parentElement; q; q = q.parentElement) yield q })()].some((q) => getComputedStyle(q).overflowX !== 'visible' && q !== document.body && q !== document.documentElement) }); return out.filter((e) => !out.includes(e.parentElement)).map((e) => `${e.tagName}.${e.className} ${Math.round(e.getBoundingClientRect().right)}`).slice(0, 5) })) }
    say('closed drawer reachable by Tab', await p.page.evaluate(() => getComputedStyle(document.querySelector('.sidebar')).visibility)); await p.close() },
]
await Promise.all([jobs[0](), jobs[1](), jobs[2]()]); await jobs[3]()
await browser.close(); server.stop()
