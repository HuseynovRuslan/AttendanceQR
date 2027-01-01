/**
 * The one list of screens. `path` is fixed, or made from the mocked company when it holds an id.
 * `key` names the picture; on the command line either the key or the route works (`approvals-operator`, `approvals/operator`).
 */

const branchId = (w) => w.branches[0]?.id ?? 'yoxdur'
/** Somebody with a full profile: presence checks, planned shifts, today's scan — or anybody the role may see. */
const personId = (w) => (w.visible.find((p) => p.seat === '5:5') ?? w.visible.find((p) => p.role === 'Employee' && p.index % 3 === 0) ?? w.visible[0])?.id ?? 'yoxdur'

/** Every child of /admin in src/App.tsx, in the order they are written there. Redirects are left out. */
export const PANEL_PAGES = [
  'dashboard', 'today', 'notifications', 'tasks', 'reports', 'payroll', 'billing', 'announcements', 'tabel', 'daily-report', 'self-corrections', 'my-area', 'settings', 'positions', 'access',
  'approvals', 'approvals/operator', 'approvals/branch', 'equipment', 'schedules', 'vote', 'birthdays', 'problems', 'shift-mismatch', 'geofence-fit', 'field-visits', 'open-records',
  'locations', 'non-working-days', 'leaves', 'hourly-leaves', 'site-visits', 'locations/:id/print-qr', 'employees', 'employees/:id', 'bulk-invite', 'device-changes', 'pin-resets',
].map((route) => ({
  key: { 'locations/:id/print-qr': 'print-qr', 'employees/:id': 'employee' }[route] ?? route.replaceAll('/', '-'),
  route,
  path: (w) => `/admin/${route.replace('locations/:id', `locations/${branchId(w)}`).replace('employees/:id', `employees/${personId(w)}`)}`,
}))

/** Screens outside the panel: nothing done to the panel may change these. The camera and GPS are refused there. */
export const OUTSIDE_PAGES = [
  { key: 'login', route: 'login', path: () => '/login', role: 'employee', signedIn: false },
  { key: 'home', route: 'home', path: () => '/home', role: 'employee' },
  // Its three checks take a second with nothing on the network; the picture is of what they end in.
  { key: 'scan', route: 'scan', path: () => '/scan', role: 'employee', waitUntilGone: 'Yoxlanılır' },
  { key: 'profiles', route: 'profiles', path: () => '/profiles', role: 'employee' },
]

/** 'all' = the panel, 'outside' = the four controls, otherwise a comma-separated list of names. */
export function choosePages(text) {
  const every = [...PANEL_PAGES, ...OUTSIDE_PAGES]
  return text.split(',').map((s) => s.trim()).filter(Boolean).flatMap((name) => {
    if (name === 'all') return PANEL_PAGES
    if (name === 'outside') return OUTSIDE_PAGES
    const page = every.find((p) => p.key === name || p.route === name)
    if (!page) throw new Error(`No page called «${name}». Known: all, outside, ${every.map((p) => p.key).join(', ')}`)
    return [page]
  })
}
