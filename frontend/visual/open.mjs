import { launch, openPanel, readArgs, startServer } from './lib.mjs'
import { choosePages } from './pages.mjs'

/** Opens the panel in a real window to click around in: same invented data, running clock, motion on. */

const args = readArgs(process.argv.slice(2), { page: 'dashboard', role: 'admin', scenario: 'normal', theme: 'light', lang: 'az', locale: 'az-AZ', size: 'window' })
const [target] = choosePages(args.page)

const server = await startServer()
const browser = await launch({ headed: true })
const closed = new Promise((resolve) => browser.once('disconnected', resolve))
try {
  const p = await openPanel({ browser, role: target.role ?? args.role, scenario: args.scenario, theme: args.theme, lang: args.lang, locale: args.locale, viewport: args.size, signedIn: target.signedIn !== false, ticking: true })
  // Closing the window (its last page) is how one leaves; the browser itself would stay in the background.
  p.page.once('close', () => { void browser.close() })
  await p.visit(target)
  console.log('Panel açıldı. Məlumatlar uydurmadır, istədiyiniz yerə basa bilərsiniz; bitirəndə pəncərəni bağlayın.')
  await closed
  if (p.api.missing.size) console.log(`Cavabı yazılmamış ünvanlar:\n  ${[...p.api.missing].join('\n  ')}`)
} finally {
  await browser.close()
  server.stop()
}
