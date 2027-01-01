import { launch, openPanel, startServer, warmUp, APP } from './lib.mjs'
/** The menu, the frame and the dashboard, proven on the page itself: positions, reach, motion. No pictures. */
const server = await startServer(); const browser = await launch(); if (!server.reused) await warmUp(browser)
let bad = 0
const is = (name, ok, seen) => { if (!ok) bad++; console.log(`${ok ? 'ok ' : 'XX '} ${name}${ok ? '' : ` → ${JSON.stringify(seen)}`}`) }
const box = (page, sel) => page.evaluate((q) => { const e = document.querySelector(q); if (!e) return null; const r = e.getBoundingClientRect(); return { x: Math.round(r.left * 10) / 10, y: Math.round(r.top * 10) / 10, w: Math.round(r.width * 10) / 10, h: Math.round(r.height * 10) / 10, r: Math.round(r.right * 10) / 10 } }, sel)
const wait = (p, ms) => p.page.waitForTimeout(ms)

async function wide() {
  const p = await openPanel({ browser, viewport: 'desktop', ticking: true }); const page = p.page; await p.visit('/admin/dashboard')
  const s = await page.evaluate(() => ({ groups: [...document.querySelectorAll('.nav-group')].map((g) => [g.textContent, g.getAttribute('aria-expanded')]), links: document.querySelectorAll('.sidebar-nav a.nav-item').length, font: getComputedStyle(document.querySelector('.nav-label')).fontFamily, two: [...document.querySelectorAll('.sidebar .nav-label')].filter((l) => l.getBoundingClientRect().height > 24).map((l) => l.textContent) }))
  is('first visit: every group open', s.groups.length === 5 && s.groups.every((g) => g[1] === 'true'), s.groups); console.log('   links', s.links, s.font, 'two-line names', s.two)
  is('menu 240, page beside it', (await box(page, '.sidebar')).w === 240 && (await box(page, '.main')).x === 240, await box(page, '.main'))
  // narrow
  // In its first second the dashboard counts its numbers up and draws the map, and every motion has fewer frames.
  await page.waitForTimeout(1200)
  await page.evaluate(() => { window.__m = []; const t0 = performance.now(); (function f() { const r = (q) => document.querySelector(q)?.getBoundingClientRect(); window.__m.push([Math.round(performance.now() - t0), Math.round(r('.sidebar').width), Math.round(r('.main').left), Math.round(r('.nav-top .nav-item svg').top)]); if (performance.now() - t0 < 900) requestAnimationFrame(f) })() })
  await page.click('.menu-toggle'); await wait(p, 950)
  const m = await page.evaluate(() => window.__m); const steps = new Set(m.map((x) => x[1]))
  is('narrows in many small steps', steps.size > 8, [...steps]); is('page follows the menu exactly', m.every((x) => Math.abs(x[1] - x[2]) <= 1), m.filter((x) => Math.abs(x[1] - x[2]) > 1).slice(0, 4))
  is('narrow: 72', (await box(page, '.sidebar')).w === 72 && (await box(page, '.main')).x === 72, await box(page, '.sidebar'))
  const icons = await page.evaluate(() => [...document.querySelectorAll('.nav-top .nav-item > svg, .nav-group-icon, .sidebar-footer svg')].map((e) => { const r = e.getBoundingClientRect(); return [Math.round((r.left + r.width / 2) * 10) / 10, getComputedStyle(e).opacity] }))
  is('every icon in the middle of the strip', icons.every(([x]) => Math.abs(x - 36) <= 1), icons)
  const logo = await page.evaluate(() => { const e = document.querySelector('.menu-logo'), r = e.getBoundingClientRect(); return [r.left, r.right, 100 * r.width / r.height, 100 * e.naturalWidth / e.naturalHeight].map(Math.round) }); is('logo inside the strip', logo[0] >= 5 && logo[1] <= 67, logo); is('logo not squeezed', Math.abs(logo[2] - logo[3]) <= 12, logo)
  is('fold button in the head of the menu', await page.evaluate(() => { const b = document.querySelector('.menu-toggle'), r = b.getBoundingClientRect(); return !!b.closest('.menu-head') && r.left >= 0 && r.right <= 72 && b.contains(document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2)) }))
  is('strip does not scroll', await page.evaluate(() => { const n = document.querySelector('.sidebar-nav'); return n.scrollHeight <= n.clientHeight }), await page.evaluate(() => [document.querySelector('.sidebar-nav').scrollHeight, document.querySelector('.sidebar-nav').clientHeight]))
  const map = await page.evaluate(() => { const c = document.querySelector('.leaflet-container').getBoundingClientRect(); const t = [...document.querySelectorAll('.leaflet-tile')].map((i) => i.getBoundingClientRect()); return { right: Math.round(c.right), tiles: Math.round(Math.max(...t.map((r) => r.right))) } }); is('map filled to its edge', map.tiles >= map.right, map)
  // the account
  const account = page.locator('.account'); await account.click(); await wait(p, 260); const beside = await box(page, '.nav-flyout'); is('narrow: account menu beside the strip, whole', beside.x >= 72 && beside.y >= 0 && beside.y + beside.h <= 768, beside); await page.keyboard.press('Escape'); await wait(p, 60)
  // the list beside
  const group = page.locator('.nav-group').nth(1); await group.hover(); await wait(p, 60); is('a passing mouse opens nothing', !(await page.$('.nav-flyout'))); await wait(p, 400)
  is('a resting mouse opens the list', !!(await page.$('.nav-flyout')) && (await page.locator('.nav-flyout a').count()) === 5, await page.locator('.nav-flyout a').allInnerTexts())
  await wait(p, 200); const fly = await box(page, '.nav-flyout'); is('list stands beside the strip', fly.x >= 72 && fly.x < 90 && fly.w === 248, fly)
  is('list has the panel font', (await page.evaluate(() => getComputedStyle(document.querySelector('.nav-flyout .nav-label')).fontFamily)).startsWith('Onest'))
  await page.mouse.move(fly.x + 60, fly.y + 60, { steps: 6 }); await wait(p, 400); is('stays while the mouse is in it', !!(await page.$('.nav-flyout'))); await page.mouse.move(700, 600); await wait(p, 420); is('goes when the mouse goes', !(await page.$('.nav-flyout')))
  await group.focus(); await page.keyboard.press('Enter'); await wait(p, 120); is('keyboard: opens and enters the list', await page.evaluate(() => document.querySelector('.nav-flyout')?.contains(document.activeElement))); await page.keyboard.press('Escape'); await wait(p, 60)
  is('Esc closes and returns', await page.evaluate(() => !document.querySelector('.nav-flyout') && document.activeElement.classList.contains('nav-group')))
  await group.click(); await wait(p, 100); await page.locator('.nav-flyout a').nth(1).click(); await p.settle(); is('a row of the list opens its page', page.url().endsWith('/admin/tabel') && !(await page.$('.nav-flyout')), page.url())
  is('its group is marked', await page.evaluate(() => document.querySelector('.has-current .nav-section-title')?.textContent === 'Hesabat'))
  await page.reload(); await p.settle(); is('remembered after a reload', (await box(page, '.sidebar')).w === 72)
  await page.click('.menu-toggle'); await wait(p, 900); is('widens back', (await box(page, '.sidebar')).w === 240)
  is('row of the open page in sight', await page.evaluate(() => { const r = document.querySelector('.sidebar-nav .nav-item.active').getBoundingClientRect(), n = document.querySelector('.sidebar-nav').getBoundingClientRect(); return r.top >= n.top - 1 && r.bottom <= n.bottom + 1 }))
  // the account
  await account.click(); await wait(p, 260); const above = await box(page, '.nav-flyout'), foot = await box(page, '.account')
  is('account menu stands over its button, as wide as it', Math.abs(above.x - foot.x) < 1 && Math.abs(above.w - foot.w) < 1 && above.y + above.h <= foot.y, [above, foot])
  is('its rows can be pressed', await page.evaluate(() => [...document.querySelectorAll('.nav-flyout button')].every((b) => { const r = b.getBoundingClientRect(); return b.contains(document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2)) })) && (await page.locator('.nav-flyout button').allInnerTexts()).join() === 'Ayarlar,Kömək,Çıxış', await page.locator('.nav-flyout button').allInnerTexts())
  await page.locator('.nav-flyout button', { hasText: 'Kömək' }).click(); await wait(p, 400)
  is('help covers the page and the menu', await page.evaluate(() => { const d = document.querySelector('.panel-drawer').getBoundingClientRect(); return Math.round(d.right) === innerWidth && d.top === 0 && Math.round(d.bottom) === innerHeight && !!document.elementFromPoint(20, 300).closest('.panel-drawer-back') })); await page.keyboard.press('Escape'); await wait(p, 80)
  is('Esc closes the help and returns to the account', await page.evaluate(() => !document.querySelector('.panel-drawer') && document.activeElement.classList.contains('account')))
  await account.click(); await page.locator('.nav-flyout button', { hasText: 'Ayarlar' }).click(); await p.settle(); is('settings open', page.url().endsWith('/admin/settings') && !!(await page.$('.set-page')), page.url())
  is('company named once', await page.evaluate(() => { const name = document.querySelector('.topbar-name').textContent; return name.length > 1 && !document.querySelector('.sidebar').textContent.includes(name) && document.querySelector('.topbar').textContent.split(name).length === 2 }), await page.evaluate(() => document.querySelector('.topbar').textContent))
  // «Ayarlar»: one press of «back» after saving; the help does not stay over the next page
  const sw = page.locator('#bildirisler [role=switch]').first(); await sw.click(); await page.locator('#bildirisler button', { hasText: 'Yadda saxla' }).click(); await page.waitForSelector('text=Yadda saxlanıldı'); await wait(p, 200)
  await sw.click(); await account.click(); await page.locator('.nav-flyout button', { hasText: 'Kömək' }).click(); await wait(p, 350); await page.locator('.help-topic summary').first().click(); await page.locator('.help-topic[open] a.btn').click(); await wait(p, 200)
  is('unsaved: the question stands over the help', await page.evaluate(() => { const r = document.querySelector('[role=alertdialog]').getBoundingClientRect(); return !!document.elementFromPoint(r.left + r.width / 2, r.top + 20).closest('[role=alertdialog]') }))
  await page.keyboard.press('Tab'); await page.keyboard.press('Tab'); is('Tab stays in the question', await page.evaluate(() => !!document.activeElement.closest('[role=alertdialog]')))
  await page.keyboard.press('Escape'); await wait(p, 100); is('Esc closes the question only', await page.evaluate(() => !document.querySelector('[role=alertdialog]') && !!document.querySelector('.panel-drawer')))
  await page.locator('.help-topic[open] a.btn').click(); await page.locator('[role=alertdialog] button', { hasText: 'Saxlamadan çıx' }).click(); await p.settle(); is('the help is gone from the next page', !page.url().endsWith('/settings') && !(await page.$('.panel-drawer')), page.url())
  await account.click(); await page.locator('.nav-flyout button', { hasText: 'Ayarlar' }).click(); await p.settle()
  await sw.click(); await page.locator('#bildirisler button', { hasText: 'Yadda saxla' }).click(); await page.waitForSelector('text=Yadda saxlanıldı'); await wait(p, 200); await page.goBack(); await p.settle(); is('saved: one «back» leaves the settings', !page.url().endsWith('/settings'), page.url()); await p.visit('/admin/settings')
  // the look and the language
  const paper = () => page.evaluate(() => getComputedStyle(document.querySelector('.content .card')).backgroundColor)
  const light = await paper(); await page.locator('[role=group][aria-label=Rəng] button', { hasText: 'Tünd' }).click(); await wait(p, 300); is('«Tünd» darkens the cards', light === 'rgb(255, 255, 255)' && await paper() !== light, [light, await paper()])
  await page.locator('[role=group][aria-label=Rəng] button', { hasText: 'İşıqlı' }).click(); await wait(p, 300); is('«İşıqlı» brings them back', await paper() === light, await paper())
  await page.locator('[role=group][aria-label=Dil] button', { hasText: 'Русский' }).click(); await page.waitForFunction(() => document.documentElement.lang === 'ru'); await wait(p, 300)
  is('Russian: menu, heading, switches', await page.evaluate(() => /Настройки/.test(document.querySelector('.page-head').textContent) && ![...document.querySelectorAll('.sidebar .nav-label, .content h2')].some((e) => /[əğı]/.test(e.textContent))), await page.evaluate(() => [...document.querySelectorAll('.sidebar .nav-label, .content h2')].map((e) => e.textContent)))
  await page.locator('.content .seg button', { hasText: 'Azərbaycanca' }).click(); await page.waitForFunction(() => document.documentElement.lang === 'az'); await wait(p, 200); is('Azerbaijani again, word for word', await page.evaluate(() => document.querySelector('.page-head').textContent.includes('Ayarlar')), await page.evaluate(() => document.querySelector('.page-head').textContent))
  // folding
  const head = page.locator('.nav-group', { hasText: 'İşçilər' }); await head.click(); await page.mouse.move(700, 500); await wait(p, 700)
  is('a folded group is closed and out of reach', await page.evaluate(() => { const g = [...document.querySelectorAll('.nav-section')].find((x) => x.textContent.startsWith('İşçilər')); return g.querySelector('.nav-fold').getBoundingClientRect().height === 0 && g.querySelector('.nav-fold').hasAttribute('inert') }))
  await page.reload(); await p.settle(); is('stays folded after a reload', await head.getAttribute('aria-expanded') === 'false')
  await head.hover(); await wait(p, 600); is('rests: unfolds under the mouse', await head.getAttribute('aria-expanded') === 'true'); await page.mouse.move(700, 500); await wait(p, 700); is('folds when the mouse leaves', await head.getAttribute('aria-expanded') === 'false')
  await page.evaluate(() => document.querySelector('a[href="/admin/employees"]').click()); await p.settle(); await wait(p, 400); is('the open page shows its group', await head.getAttribute('aria-expanded') === 'true')
  is('no errors', p.log.pageErrors.length + p.log.consoleErrors.length === 0, [...p.log.pageErrors, ...p.log.consoleErrors].slice(0, 3)); await p.close()
}
async function frame() {
  const p = await openPanel({ browser, viewport: 'wide' }); const page = p.page
  await p.visit('/admin/dashboard'); const w = await page.evaluate(() => { const l = document.querySelector('.lux').getBoundingClientRect(), c = document.querySelector('.content'); const s = getComputedStyle(c); return [Math.round(l.width), Math.round(c.clientWidth - parseFloat(s.paddingLeft) - parseFloat(s.paddingRight))] }); is('dashboard as wide as the page', w[0] === w[1], w)
  console.log('   ', JSON.stringify(await page.evaluate(() => Object.fromEntries(['.lux-hero', '.lux-pills', '.lux-grid > :nth-child(1)', '.lux-grid > :nth-child(2)', '.lux-map', '.lux-feed', '.lux-trend', '.lux-bottom', '.hrs-strip', '.hrs-cats'].map((q) => { const r = document.querySelector(q)?.getBoundingClientRect(); return [q, r && `${Math.round(r.width)}×${Math.round(r.height)}`] })))))
  await page.hover('.lux-pill:not(.static)'); is('sign on a card is ›', await page.evaluate(() => getComputedStyle(document.querySelector('.lux-pill:not(.static)'), '::after').content) === '"›"')
  await page.click('.lux-chip:nth-of-type(3)'); await page.click('.lux-trend .inp:has(svg)')
  is('date list whole and on top', await page.evaluate(() => [...document.querySelectorAll('.lux-trend .dropdown-item')].every((b) => { b.scrollIntoView({ block: 'nearest' }); const r = b.getBoundingClientRect(); return document.elementFromPoint(r.left + 20, r.top + r.height / 2) === b }) && document.querySelector('.dropdown-item').parentElement.getBoundingClientRect().bottom > document.querySelector('.lux-trend').getBoundingClientRect().bottom))
  await page.keyboard.press('Escape')
  // first visit of a page
  await page.evaluate(() => { document.querySelector('.sidebar-nav').scrollTop = 120 }); await p.context.route(/LocationsPage/, async (r) => { await new Promise((d) => setTimeout(d, 700)); await r.fallback() })
  await page.evaluate(() => { window.scrollTo(0, 900); document.querySelector('a[href="/admin/locations"]').click() }); await page.waitForTimeout(250)
  const loading = await page.evaluate(() => ({ menu: document.querySelector('.sidebar').checkVisibility(), bar: document.querySelector('.topbar').checkVisibility(), wait: !!document.querySelector('.page-wait') })); is('menu and bar stay while a page loads', loading.menu && loading.bar && loading.wait, loading); await p.settle(); is('new page starts at its top', await page.evaluate(() => scrollY) === 0)
  // leaving the panel without a reload
  is('panel font', (await page.evaluate(() => getComputedStyle(document.body).fontFamily)).startsWith('Onest')); await page.evaluate(() => document.querySelector('.sidebar-footer a[href="/home"]').click()); await p.settle()
  is('«İşçi rejimi»: Manrope again', await page.evaluate(() => location.pathname === '/home' && getComputedStyle(document.body).fontFamily.startsWith('Manrope')), page.url()); await p.close()
}
async function support() {
  const p = await openPanel({ browser })
  await p.context.addInitScript(() => { localStorage.setItem('attendanceqr.impersonation', JSON.stringify({ tenantName: 'Sınaq', adminName: 'Sınaq' })); for (const k of ['attendanceqr.jwt.super']) localStorage.setItem(k, 'x') })
  await p.visit('/admin/dashboard')
  const s = await p.page.evaluate(() => ({ strip: document.querySelector('[role=alert]')?.getBoundingClientRect().bottom, menu: document.querySelector('.sidebar').getBoundingClientRect().top, bar: document.querySelector('.topbar').getBoundingClientRect().top })); is('support strip: menu begins under it', s.strip > 20 && Math.abs(s.menu - s.strip) < 1 && Math.abs(s.bar - s.strip) < 1, s); await p.close()
}
async function small() {
  const t = await openPanel({ browser, viewport: 'tablet' }); await t.visit('/admin/dashboard'); is('tablet 820: menu 240', (await box(t.page, '.sidebar')).w === 240 && (await box(t.page, '.main')).x === 240, await box(t.page, '.sidebar')); await t.page.click('.menu-toggle'); await t.page.waitForTimeout(100); is('tablet: narrows', (await box(t.page, '.sidebar')).w === 72); await t.page.tap('.nav-group:nth-of-type(1)'); await t.page.waitForTimeout(100); is('tablet: a tap opens the list', !!(await t.page.$('.nav-flyout'))); await t.close()
  const p = await openPanel({ browser, viewport: 'phone' }); await p.context.addInitScript(() => localStorage.setItem('qrlog.panel', '{"narrow":true,"folded":[]}')); await p.visit('/admin/dashboard')
  is('phone: closed drawer out of reach', await p.page.evaluate(() => getComputedStyle(document.querySelector('.sidebar')).visibility) === 'hidden'); is('phone: no sideways scroll', await p.page.evaluate(() => document.documentElement.scrollWidth) === 390, await p.page.evaluate(() => document.documentElement.scrollWidth))
  await p.visit('/admin/tabel'); is('phone: the words of the bar are whole', await p.page.evaluate(() => { const e = document.querySelector('.topbar-name'), bar = document.querySelector('.topbar').getBoundingClientRect(), r = e.getBoundingClientRect(); return e.scrollHeight <= e.clientHeight + 1 && r.bottom <= bar.bottom && r.top >= bar.top }), await p.page.evaluate(() => document.querySelector('.topbar-name').innerText)); await p.visit('/admin/dashboard')
  await p.page.tap('.hamburger-btn'); await p.page.waitForTimeout(350); const d = await box(p.page, '.sidebar'); is('phone: drawer with words even if narrow was chosen', d.x === 0 && d.w === 240 && await p.page.evaluate(() => getComputedStyle(document.querySelector('.nav-label')).opacity === '1' && document.querySelectorAll('.nav-group[aria-expanded=true]').length === 5), d); await p.close()
}
// The first one counts the frames of the motion, so nothing else may run beside it.
await wide()
await Promise.all([frame(), support().then(small)])
await browser.close(); server.stop(); console.log(bad ? `${bad} WRONG` : 'ALL RIGHT'); process.exitCode = bad ? 1 : 0
