import { launch, openPanel, startServer } from './lib.mjs'

/** Runs in the page: presses the button and counts the frames the menu is drawn in on its way. */
function press() {
  return new Promise((done) => {
    const at = [], widths = []
    const start = performance.now()
    document.querySelector('.menu-toggle').click()
    function frame() {
      at.push(performance.now() - start)
      widths.push(Math.round(document.querySelector('.sidebar').getBoundingClientRect().width))
      if (at.at(-1) < 480) { requestAnimationFrame(frame); return }
      done({ frames: new Set(widths).size, worst: Math.round(Math.max(...at.slice(1).map((x, i) => x - at[i]))) })
    }
    frame()
  })
}

const server = await startServer(); const browser = await launch({ headed: process.argv.includes('--headed') })
for (const name of (process.argv[2] ?? 'dashboard,tasks,today,tabel,schedules,employees').split(',')) {
  const p = await openPanel({ browser, viewport: 'wide', ticking: true }); await p.visit('/admin/' + name); await p.page.waitForTimeout(1200)
  const out = []
  for (let i = 0; i < 4; i++) { out.push(await p.page.evaluate(press)); await p.page.waitForTimeout(400) }
  console.log(name.padEnd(10), out.map((o) => `${o.frames} frames, worst ${o.worst} ms`).join(' | ')); await p.close()
}
await browser.close(); server.stop()
