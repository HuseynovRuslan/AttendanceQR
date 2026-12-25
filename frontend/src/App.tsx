import { Suspense, useEffect, useState } from 'react'
import { Navigate, Route, Routes, useLocation } from 'react-router-dom'
import { useAppUpdate } from './lib/useAppUpdate'
import { mayReloadOnce } from './lib/staleBundle'
import { lazyRoute, RELOADS_RELEASED, reloadPageNow, reloadsHeld } from './lib/chunkLoad'
import { loadScannerModule } from './lib/scannerModule'
import { startOfflineSync } from './lib/offlineSync'
import { startSiteVisitSync } from './lib/siteVisits'
import { ProtectedRoute } from './components/ProtectedRoute'
import { AdminRoute, PanelPage } from './components/AdminRoute'
import { ImpersonationBanner } from './components/ImpersonationBanner'
import { EndedSessionNotice } from './components/EndedSessionNotice'
import { ForegroundPushBanner } from './components/ForegroundPushBanner'
import { AdminIndexRedirect } from './components/AdminIndexRedirect'
import { HomeRedirect } from './components/HomeRedirect'
import { useAuth } from './auth/AuthContext'
import { getImpersonation } from './api/client'
import { isIosApp, isNativeApp, isOperatorHost, isWebOnlyPath } from './lib/host'
import { LoginPage } from './pages/LoginPage'
import { ActivatePage } from './pages/ActivatePage'
import { ForgotPinPage } from './pages/ForgotPinPage'
import { ScanPage } from './pages/ScanPage'
import { HistoryPage } from './pages/HistoryPage'
import { FaceConsentGate } from './components/FaceConsentGate'
import { ProfilesPage } from './pages/ProfilesPage'
import { DeviceChangeRequestPage } from './pages/DeviceChangeRequestPage'
import { EmployeeLayout } from './pages/EmployeeLayout'
import { SetPinPage } from './pages/SetPinPage'
import { HomePage } from './pages/HomePage'
import { StatsPage } from './pages/StatsPage'
import { PrivacyPage } from './pages/PrivacyPage'
import { HelpChatPage } from './pages/HelpChatPage'
import { NotificationsPage } from './pages/NotificationsPage'
import { MenuPage } from './pages/MenuPage'
import { NotificationSettingsPage } from './pages/NotificationSettingsPage'

// The employee pages above are imported eagerly on purpose: they are the whole app for almost
// everyone who opens it, and the ScanPage component especially must render instantly (its pre-scan
// UI, GPS and device checks) rather than wait on a lazy route chunk at the gate. Its ONE heavy
// dependency, the html5-qrcode library (~110 kB gzipped), is the exception: ScanPage imports it
// dynamically and prefetches it at mount, so the QR decoder stays out of the cold-start bundle every
// employee downloads to reach Login/Home, yet is in hand by the time the camera opens (and the
// service worker caches it after the first scan).
//
// Everything below is loaded on demand. The admin panel is the only consumer of leaflet (~150 kB)
// and jspdf, and the kiosk display is the only one that needs qrcode.react — none of which an
// employee's phone has any use for. Splitting by route is what keeps those libraries out of their
// download rather than merely off their screen.
//
// Through lazyRoute, not React.lazy: a route's file that does not load is asked for again twice, and then reloads
// the page once — it used to be the error screen at once («Importing a module script failed», /field, N3).
const KioskPage = lazyRoute(() => import('./pages/KioskPage').then(m => ({ default: m.KioskPage })))
const AdminLayout = lazyRoute(() => import('./pages/admin/AdminLayout').then(m => ({ default: m.AdminLayout })))
const DashboardPage = lazyRoute(() => import('./pages/admin/DashboardPage').then(m => ({ default: m.DashboardPage })))
const TodayPage = lazyRoute(() => import('./pages/admin/TodayPage').then(m => ({ default: m.TodayPage })))
const NotificationCenterPage = lazyRoute(() => import('./pages/admin/NotificationCenterPage').then(m => ({ default: m.NotificationCenterPage })))
const TasksPage = lazyRoute(() => import('./pages/admin/TasksPage').then(m => ({ default: m.TasksPage })))
const GroupBoardPage = lazyRoute(() => import('./pages/hq/GroupBoardPage').then(m => ({ default: m.GroupBoardPage })))
const PayrollPage = lazyRoute(() => import('./pages/admin/PayrollPage').then(m => ({ default: m.PayrollPage })))
const BillingPage = lazyRoute(() => import('./pages/admin/BillingPage').then(m => ({ default: m.BillingPage })))
const AnnouncementsPage = lazyRoute(() => import('./pages/admin/AnnouncementsPage').then(m => ({ default: m.AnnouncementsPage })))
const BirthdaysPage = lazyRoute(() => import('./pages/admin/BirthdaysPage').then(m => ({ default: m.BirthdaysPage })))
const VotePage = lazyRoute(() => import('./pages/VotePage').then(m => ({ default: m.VotePage })))
// Kitabxana 2.0 and PRIZMA are gone from QRLog — their camera screens, the link sign-ins (/kitabxana,
// /signin/:app) and the scanner's Kitabxana QR — on the owner's word, 04.12.2026: «lazım deyil».
const MyAreaPage = lazyRoute(() => import('./pages/admin/MyAreaPage').then(m => ({ default: m.MyAreaPage })))
const TabelPage = lazyRoute(() => import('./pages/admin/TabelPage').then(m => ({ default: m.TabelPage })))
const DailyReportPage = lazyRoute(() => import('./pages/admin/DailyReportPage').then(m => ({ default: m.DailyReportPage })))
const PositionsPage = lazyRoute(() => import('./pages/admin/PositionsPage').then(m => ({ default: m.PositionsPage })))
const AccessPage = lazyRoute(() => import('./pages/admin/AccessPage').then(m => ({ default: m.AccessPage })))
// Change requests — real screens on /api/approvals. Their chunk loads only when somebody opens them.
const ApprovalCenterPage = lazyRoute(() => import('./pages/admin/approvals/ApprovalCenterPage').then(m => ({ default: m.ApprovalCenterPage })))
const OperatorDashboardPage = lazyRoute(() => import('./pages/admin/approvals/OperatorDashboardPage').then(m => ({ default: m.OperatorDashboardPage })))
const TimekeeperWorkspacePage = lazyRoute(() => import('./pages/admin/approvals/TimekeeperWorkspacePage').then(m => ({ default: m.TimekeeperWorkspacePage })))
const EquipmentPage = lazyRoute(() => import('./pages/admin/EquipmentPage').then(m => ({ default: m.EquipmentPage })))
// Design prototypes (demo data, nothing saved) exist only in a development build or one built with
// VITE_PROTOTYPES=on. A production build folds this to `false`, and the prototype's chunk is not emitted at all.
const PROTOTYPES = import.meta.env.DEV || import.meta.env.VITE_PROTOTYPES === 'on'
const ApprovalsPrototype = PROTOTYPES
  ? lazyRoute(() => import('./pages/proto/approvals/ProtoApp').then(m => ({ default: m.ProtoApp })))
  : null
const SchedulesPage = lazyRoute(() => import('./pages/admin/SchedulesPage').then(m => ({ default: m.SchedulesPage })))
const VoteResultsPage = lazyRoute(() => import('./pages/admin/VoteResultsPage').then(m => ({ default: m.VoteResultsPage })))
const ReportsPage = lazyRoute(() => import('./pages/admin/ReportsPage').then(m => ({ default: m.ReportsPage })))
const LocationsPage = lazyRoute(() => import('./pages/admin/LocationsPage').then(m => ({ default: m.LocationsPage })))
const NonWorkingDaysPage = lazyRoute(() => import('./pages/admin/NonWorkingDaysPage').then(m => ({ default: m.NonWorkingDaysPage })))
const LeavesPage = lazyRoute(() => import('./pages/admin/LeavesPage').then(m => ({ default: m.LeavesPage })))
const PrintQrPage = lazyRoute(() => import('./pages/admin/PrintQrPage').then(m => ({ default: m.PrintQrPage })))
const EmployeesPage = lazyRoute(() => import('./pages/admin/EmployeesPage').then(m => ({ default: m.EmployeesPage })))
const EmployeeProfilePage = lazyRoute(() => import('./pages/admin/EmployeeProfilePage').then(m => ({ default: m.EmployeeProfilePage })))
const DeviceChangesPage = lazyRoute(() => import('./pages/admin/DeviceChangesPage').then(m => ({ default: m.DeviceChangesPage })))
const PinResetsPage = lazyRoute(() => import('./pages/admin/PinResetsPage').then(m => ({ default: m.PinResetsPage })))
const ProblemsPage = lazyRoute(() => import('./pages/admin/ProblemsPage').then(m => ({ default: m.ProblemsPage })))
const ShiftMismatchPage = lazyRoute(() => import('./pages/admin/ShiftMismatchPage').then(m => ({ default: m.ShiftMismatchPage })))
const GeofenceFitPage = lazyRoute(() => import('./pages/admin/GeofenceFitPage').then(m => ({ default: m.GeofenceFitPage })))
const OpenRecordsPage = lazyRoute(() => import('./pages/admin/OpenRecordsPage').then(m => ({ default: m.OpenRecordsPage })))
const SelfCorrectionsPage = lazyRoute(() => import('./pages/admin/SelfCorrectionsPage').then(m => ({ default: m.SelfCorrectionsPage })))
const BulkInvitePage = lazyRoute(() => import('./pages/admin/BulkInvitePage').then(m => ({ default: m.BulkInvitePage })))
const FieldVisitsAdminPage = lazyRoute(() => import('./pages/admin/FieldVisitsAdminPage').then(m => ({ default: m.FieldVisitsAdminPage })))
const FieldVisitsPage = lazyRoute(() => import('./pages/FieldVisitsPage').then(m => ({ default: m.FieldVisitsPage })))
const HourlyLeavePage = lazyRoute(() => import('./pages/HourlyLeavePage').then(m => ({ default: m.HourlyLeavePage })))
const HourlyLeavesAdminPage = lazyRoute(() => import('./pages/admin/HourlyLeavesAdminPage').then(m => ({ default: m.HourlyLeavesAdminPage })))
const FaceConsentPage = lazyRoute(() => import('./pages/FaceConsentPage').then(m => ({ default: m.FaceConsentPage })))
const SiteVisitPage = lazyRoute(() => import('./pages/SiteVisitPage').then(m => ({ default: m.SiteVisitPage })))
const SiteVisitsAdminPage = lazyRoute(() => import('./pages/admin/SiteVisitsAdminPage').then(m => ({ default: m.SiteVisitsAdminPage })))
// Şirkət qeydiyyatını yeni müştəri açır, işçi yox — ona görə işçinin telefonuna yüklənən əsas paketə düşmür.
const RegisterPage = lazyRoute(() => import('./pages/RegisterPage').then(m => ({ default: m.RegisterPage })))
// The operator console (admin.qrlog.az) is its own chunk — only that host ever loads it.
const OperatorRoutes = lazyRoute(() => import('./pages/operator/OperatorRoutes').then(m => ({ default: m.OperatorRoutes })))
const OperatorLoginPage = lazyRoute(() => import('./pages/operator/OperatorLoginPage').then(m => ({ default: m.OperatorLoginPage })))

/** Reloads the app once a newer build exists. Silent by design: employees will not tap an "update"
 *  banner, and an installed PWA is otherwise stuck on whatever bundle it launched with. Never fires
 *  mid-scan or mid-activation, where a reload would throw away work in progress. */
export function AutoUpdater() {
  const newBuildId = useAppUpdate()
  const { pathname } = useLocation()
  // A scan closed with «Bağla» goes on in the background, its selfie and position only in memory until it is answered
  // or kept on the phone — and «Bağla» leads here, to /home. The reload waits for it, and is asked again when it ends
  // (Faza 1.1 review, NIT 3).
  const [scanEnded, setScanEnded] = useState(0)
  useEffect(() => {
    const ended = () => setScanEnded((n) => n + 1)
    window.addEventListener(RELOADS_RELEASED, ended)
    return () => window.removeEventListener(RELOADS_RELEASED, ended)
  }, [])

  useEffect(() => {
    if (!newBuildId) return
    if (pathname === '/scan' || pathname === '/activate') return
    if (reloadsHeld()) return

    // Belt and braces: if a reload somehow served the same stale bundle again (a cached index.html
    // would do it), we would spin forever. One attempt per published build, per tab — the same key
    // and rule the scan page uses (lib/staleBundle).
    if (!mayReloadOnce('attendanceqr.reloadedFor', newBuildId)) return
    reloadPageNow()
  }, [newBuildId, pathname, scanEnded])

  return null
}

/** Shown while a lazily-loaded route's chunk is in flight. Deliberately quiet: on a fast connection
 *  it flashes for a few frames, and a spinner there reads as jank rather than progress. */
function RouteFallback() {
  return <div style={{ minHeight: '60vh' }} aria-busy="true" />
}

/** Drains any scans made offline back to the server — on load and whenever the connection returns.
 *  No-op when signed out or the queue is empty. */
function OfflineSyncer() {
  // Re-run when the SIGNED-IN employee changes. The queue only replays its owner's scans, and login
  // is an SPA state change with no remount — so with an empty dep list the one moment a waiting scan
  // becomes replayable (its owner signing in on a shared phone) was the one moment nothing drained,
  // and by the next cold open it was past the 18-hour window and discarded.
  const { employeeId } = useAuth()
  useEffect(() => startOfflineSync(), [employeeId])
  // Site visits made with no connection: their own queue, sent the same way (lib/siteVisits).
  useEffect(() => startSiteVisitSync(), [employeeId])
  return null
}

/** Warm the QR-scanner chunk in the background at idle, after the first paint. ScanPage imports
 *  html5-qrcode dynamically (to keep it out of the cold-start bundle), so without this an employee who
 *  went offline between opening the app and their first-ever scan would find the chunk uncached and be
 *  unable to scan. requestIdleCallback keeps it off the critical path; the service worker caches it
 *  once fetched, restoring the "available offline after first app load" guarantee. */
function ScannerPrefetch() {
  useEffect(() => {
    // The scan screen's own loader (lib/scannerModule): the copy warmed here is the one its camera uses.
    const warm = () => void loadScannerModule().catch(() => {})
    const w = window as unknown as {
      requestIdleCallback?: (cb: () => void, opts?: { timeout: number }) => number
      cancelIdleCallback?: (id: number) => void
    }
    if (w.requestIdleCallback) {
      const id = w.requestIdleCallback(warm, { timeout: 4000 })
      return () => w.cancelIdleCallback?.(id)
    }
    const t = setTimeout(warm, 2500)
    return () => clearTimeout(t)
  }, [])
  return null
}

export default function App() {
  return (
    <>
      <ImpersonationBanner />
      <EndedSessionNotice />
      <ForegroundPushBanner />
      <AutoUpdater />
      <OfflineSyncer />
      <ScannerPrefetch />
      {/* One boundary around every route: React needs a Suspense ancestor for any lazy element, and
          the eager employee routes never suspend, so they never see it. */}
      <Suspense fallback={<RouteFallback />}>
        <AppRoutes />
      </Suspense>
    </>
  )
}

function AppRoutes() {
  const { isAuthenticated } = useAuth()
  // Read before any early return below: hooks must run in the same order on every render.
  const { pathname } = useLocation()

  // The operator console is a wholly separate surface on admin.qrlog.az — not a screen inside any
  // company. While the operator is impersonating a tenant admin they hold a TENANT token, so fall
  // through to the normal tenant routes (that tenant's admin) instead of the operator shell.
  if (isOperatorHost()) {
    if (!isAuthenticated) return <OperatorLoginPage />
    if (!getImpersonation()) return <OperatorRoutes />
  }

  // iPhone app: a web-only address goes to the employee home. /home never leads back to one of these
  // (roleHome is /home there, and ProtectedRoute stops an impersonation session instead of sending it
  // to /admin), so this cannot loop. An Admin or Manager still uses every employee screen.
  if (isIosApp() && isWebOnlyPath(pathname)) {
    return <Navigate to="/home" replace />
  }

  return (
    <Routes>
      <Route path="/login" element={<LoginPage />} />
      <Route path="/activate" element={<ActivatePage />} />
      <Route path="/forgot-pin" element={<ForgotPinPage />} />
      {/* Şirkət qeydiyyatı — giriş tələb etmir. Android tətbiqi işçilər üçündür, orada qeydiyyat yoxdur:
          kimsə bu ünvana düşsə, giriş səhifəsinə yönləndiririk. */}
      <Route path="/register" element={isNativeApp() ? <Navigate to="/login" replace /> : <RegisterPage />} />
      {/* Employee mobile shell: bottom-tab pages share the EmployeeLayout (light theme + tab bar). */}
      <Route
        element={
          <ProtectedRoute>
            <EmployeeLayout />
          </ProtectedRoute>
        }
      >
        <Route path="/home" element={<HomePage />} />
        <Route path="/stats" element={<StatsPage />} />
        <Route path="/notifications" element={<NotificationsPage />} />
        <Route path="/menu" element={<MenuPage />} />
        <Route path="/menu/notifications" element={<NotificationSettingsPage />} />
      </Route>

      {/* The employee's own answer on face comparison: to see it and to change it. Under /menu, so a support session is
          kept out of it with the rest (ProtectedRoute). */}
      <Route
        path="/menu/face-consent"
        element={
          <ProtectedRoute>
            <FaceConsentPage />
          </ProtectedRoute>
        }
      />

      {/* What this app takes off your phone. Its own header, so it renders outside the tab shell —
          and it was written, then never routed, so the consent screen's "Ətraflı məlumat" link had
          nowhere to go. */}
      <Route
        path="/privacy"
        element={
          <ProtectedRoute>
            <PrivacyPage />
          </ProtectedRoute>
        }
      />

      {/* AI Köməkçi — the support chat. Own header (no tab bar): a conversation wants the whole
          screen, and the fixed composer would fight the bottom tabs for the same edge.
          Not in the iPhone app (decided 2026-12-25): what is typed there goes to OpenAI, and Apple wants a consent
          of its own for that. The row in the menu and the link on a refused scan are gone there too. */}
      <Route
        path="/help"
        element={isIosApp() ? <Navigate to="/home" replace /> : (
          <ProtectedRoute>
            <HelpChatPage />
          </ProtectedRoute>
        )}
      />

      {/* Full-screen scanner (no bottom bar) — reached from the center Scan button. */}
      <Route
        path="/scan"
        element={
          <ProtectedRoute>
            <FaceConsentGate>
              <ScanPage />
            </FaceConsentGate>
          </ProtectedRoute>
        }
      />
      <Route
        path="/history"
        element={
          <ProtectedRoute>
            <HistoryPage />
          </ProtectedRoute>
        }
      />
      {/* «Saatlıq icazə» — the employee's hourly leave requests (company opt-in feature; the page says so when off). */}
      <Route
        path="/hourly-leave"
        element={
          <ProtectedRoute>
            <HourlyLeavePage />
          </ProtectedRoute>
        }
      />
      {/* «Ziyarətlər» — a site visit: one position, one live selfie, a note (company opt-in; the page says so when off). */}
      <Route
        path="/site-visits"
        element={
          <ProtectedRoute>
            <FaceConsentGate>
              <SiteVisitPage />
            </FaceConsentGate>
          </ProtectedRoute>
        }
      />
      {/* Field / mobile attendance for the worker (GPS + selfie, no QR). */}
      <Route
        path="/field"
        element={
          <ProtectedRoute>
            <FieldVisitsPage />
          </ProtectedRoute>
        }
      />
      <Route
        path="/vote"
        element={
          <ProtectedRoute>
            <VotePage />
          </ProtectedRoute>
        }
      />
      {/* Outside the admin layout on purpose: this is shown full-screen, often on a projector, and
          a sidebar of a single company's menu items would undercut what it is showing. */}
      <Route
        path="/hq"
        element={
          <ProtectedRoute>
            <GroupBoardPage />
          </ProtectedRoute>
        }
      />
      {/* The profile IS the Profil tab now — one screen, not two that both used the word. Kept as a
          redirect rather than deleted: the AI assistant hands this path out, and an installed app can
          still be sitting on it. */}
      <Route path="/profile" element={<Navigate to="/menu" replace />} />
      {/* Several accounts on one handset — the crew phone. Not lazy-loaded: it sits one tap from the
          scanner on a device that is used where there is no signal to fetch a chunk with. */}
      <Route
        path="/profiles"
        element={
          <ProtectedRoute>
            <ProfilesPage />
          </ProtectedRoute>
        }
      />
      {/* Forced first-login PIN set (temp-PIN accounts). Guards route every other path here. */}
      <Route
        path="/set-pin"
        element={
          <ProtectedRoute>
            <SetPinPage />
          </ProtectedRoute>
        }
      />
      <Route
        path="/device-change-request"
        element={
          <ProtectedRoute>
            <DeviceChangeRequestPage />
          </ProtectedRoute>
        }
      />

      {/* Kiosk: one URL per location, no login. */}
      <Route path="/kiosk/:locationId" element={<KioskPage />} />
      <Route path="/kiosk" element={<KioskPage />} />

      {/* Structure & approvals design prototype — development builds only (see PROTOTYPES). */}
      {ApprovalsPrototype && <Route path="/prototip/tesdiq/*" element={<ApprovalsPrototype />} />}

      {/* Admin / Manager panel. */}
      <Route
        path="/admin"
        element={
          <AdminRoute>
            <AdminLayout />
          </AdminRoute>
        }
      >
        <Route index element={<AdminIndexRedirect />} />
        <Route
          path="dashboard"
          element={
              <PanelPage path="dashboard">
                <DashboardPage />
              </PanelPage>
          }
        />
        {/* Live board — Admin + Manager (manager scoped to their locations server-side, like today). */}
        <Route path="today" element={<PanelPage path="today"><TodayPage /></PanelPage>} />
        <Route path="notifications" element={<PanelPage path="notifications"><NotificationCenterPage /></PanelPage>} />
        {/* Shared task board — access is a server-side id allowlist, so the route stays open (admin +
            manager) and the page/API 403s anyone not on the list. */}
        <Route path="tasks" element={<PanelPage path="tasks"><TasksPage /></PanelPage>} />
        <Route path="reports" element={<PanelPage path="reports"><ReportsPage /></PanelPage>} />
        {/* Payroll — Admin only (salaries are sensitive; a manager must not see them). */}
        <Route
          path="payroll"
          element={
              <PanelPage path="payroll">
                <PayrollPage />
              </PanelPage>
          }
        />
        {/* Abunəlik — Admin only. It carries what the company pays and whether it is settled; a
            manager runs a branch, not the contract. */}
        <Route
          path="billing"
          element={
              <PanelPage path="billing">
                <BillingPage />
              </PanelPage>
          }
        />
        <Route
          path="announcements"
          element={
              <PanelPage path="announcements">
                <AnnouncementsPage />
              </PanelPage>
          }
        />
        {/* Admin + Manager — the endpoint scopes a manager to their own branch, same as Hesabat. */}
        <Route path="tabel" element={<PanelPage path="tabel"><TabelPage /></PanelPage>} />
        {/* Rəhbərlik hesabatı (Telegram) — admin for the company, a structure manager for their own branches. */}
        <Route path="daily-report" element={<PanelPage path="daily-report"><DailyReportPage /></PanelPage>} />
        {/* Corrections somebody made to their own day (the single-admin rule) — read by whoever sees the days. */}
        <Route path="self-corrections" element={<PanelPage path="self-corrections"><SelfCorrectionsPage /></PanelPage>} />
        {/* The manager's own roster screen is retired: since Phase 4 there is one staff list, which reads
            the manager's own endpoints for a manager. Kept as a redirect for bookmarks and open tabs. */}
        <Route path="my-employees" element={<Navigate to="/admin/employees" replace />} />
        {/* «Mənim sahəm» — what I hold, where, and what opens for me after the switch. */}
        <Route path="my-area" element={<PanelPage path="my-area"><MyAreaPage /></PanelPage>} />
        {/* The narrow register is retired: the shared one now reads through the manager's own
            endpoints, so there is one leave screen again. The route stays as a redirect because a
            manager may have bookmarked it or have it open in a tab. */}
        <Route path="my-leaves" element={<Navigate to="/admin/leaves" replace />} />
        <Route
          path="positions"
          element={
              <PanelPage path="positions">
                <PositionsPage />
              </PanelPage>
          }
        />
        {/* Roles and who holds them where — Phase 3. Admin only while the access API is. */}
        <Route path="access" element={<PanelPage path="access"><AccessPage /></PanelPage>} />
        <Route path="approvals" element={<PanelPage path="approvals"><ApprovalCenterPage /></PanelPage>} />
        <Route path="approvals/operator" element={<PanelPage path="approvals/operator"><OperatorDashboardPage /></PanelPage>} />
        <Route path="approvals/branch" element={<PanelPage path="approvals/branch"><TimekeeperWorkspacePage /></PanelPage>} />
        {/* Equipment register — Admin only: it spans every office and site, and is not a branch
            screen. Arrived from `staging` wrapped in <AdminOnly>, which main replaced with the
            access table; see lib/panelAccess. */}
        <Route
          path="equipment"
          element={
              <PanelPage path="equipment">
                <EquipmentPage />
              </PanelPage>
          }
        />
        {/* Admin + Manager. A manager's writes are scope-checked server-side: they may define a
            shift, but not edit one another branch's staff are on. */}
        <Route path="schedules" element={<PanelPage path="schedules"><SchedulesPage /></PanelPage>} />
        <Route
          path="vote"
          element={
              <PanelPage path="vote">
                <VoteResultsPage />
              </PanelPage>
          }
        />
        <Route
          path="birthdays"
          element={
              <PanelPage path="birthdays">
                <BirthdaysPage />
              </PanelPage>
          }
        />
        {/* Foto audit is HIDDEN on purpose (owner, 2026-08-09): it listed every check-in selfie, which
            is browsing staff photos rather than auditing a specific doubt. A selfie is now opened only
            from a face-flagged row ("Şəklə bax" on the today board / employee profile). The page file
            is still in the repo — restoring it is this route + the lazy import + the nav entry. The
            route is REMOVED, not just the nav link: a hidden link on a live route is not hidden. */}
        {/* Rejected-scan log — Admin + Manager (manager scoped to their locations server-side). */}
        <Route path="problems" element={<PanelPage path="problems"><ProblemsPage /></PanelPage>} />
        <Route path="shift-mismatch" element={<PanelPage path="shift-mismatch"><ShiftMismatchPage /></PanelPage>} />
        <Route path="geofence-fit" element={<PanelPage path="geofence-fit"><GeofenceFitPage /></PanelPage>} />
        {/* Field visits board + assign — Admin + Manager (the endpoints gate on Admin,Manager). */}
        <Route path="field-visits" element={<PanelPage path="field-visits"><FieldVisitsAdminPage /></PanelPage>} />
        {/* Unclosed days — Admin only, since fixing a record (setting a check-out) is Admin only. */}
        <Route
          path="open-records"
          element={
              <PanelPage path="open-records">
                <OpenRecordsPage />
              </PanelPage>
          }
        />
        <Route
          path="locations"
          element={
              <PanelPage path="locations">
                <LocationsPage />
              </PanelPage>
          }
        />
        <Route
          path="non-working-days"
          element={
              <PanelPage path="non-working-days">
                <NonWorkingDaysPage />
              </PanelPage>
          }
        />
        <Route
          path="leaves"
          element={
              <PanelPage path="leaves">
                <LeavesPage />
              </PanelPage>
          }
        />
        <Route
          path="hourly-leaves"
          element={
              <PanelPage path="hourly-leaves">
                <HourlyLeavesAdminPage />
              </PanelPage>
          }
        />
        <Route
          path="site-visits"
          element={
              <PanelPage path="site-visits">
                <SiteVisitsAdminPage />
              </PanelPage>
          }
        />
        <Route
          path="locations/:locationId/print-qr"
          element={
              <PanelPage path="locations/:locationId/print-qr">
                <PrintQrPage />
              </PanelPage>
          }
        />
        <Route
          path="employees"
          element={
              <PanelPage path="employees">
                <EmployeesPage />
              </PanelPage>
          }
        />
        <Route
          path="employees/:id"
          element={
              <PanelPage path="employees/:id">
                <EmployeeProfilePage />
              </PanelPage>
          }
        />
        <Route
          path="bulk-invite"
          element={
              <PanelPage path="bulk-invite">
                <BulkInvitePage />
              </PanelPage>
          }
        />
        {/* Company management ("Şirkətlər") moved OUT of the tenant admin to the operator console on
            admin.qrlog.az — a customer's admin panel no longer carries platform-operator screens. */}
        <Route
          path="device-changes"
          element={
              <PanelPage path="device-changes">
                <DeviceChangesPage />
              </PanelPage>
          }
        />
        <Route
          path="pin-resets"
          element={
              <PanelPage path="pin-resets">
                <PinResetsPage />
              </PanelPage>
          }
        />
      </Route>

      {/* "/" and anything unknown → login, or the role's home if already signed in. */}
      <Route path="*" element={<HomeRedirect />} />
    </Routes>
  )
}
