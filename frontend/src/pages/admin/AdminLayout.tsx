import { useEffect, useState } from 'react'
import { Link, NavLink, Outlet, useLocation } from 'react-router-dom'
import { useAuth } from '../../auth/AuthContext'
import { useAccess } from '../../auth/AccessContext'
import { canOpen, PANEL_PAGES, pagesAfterSwitch } from '../../lib/panelAccess'
import { getImpersonation } from '../../api/client'
import { useBranding, useFeatureEnabled, FEATURE } from '../../branding/BrandingContext'
import { BrandLogo } from '../../components/BrandLogo'
import { NotificationBell } from '../../components/NotificationBell'
import { getSidebarBadges, type SidebarBadges } from '../../api/notifications'
import { getHourlyLeavePendingCount } from '../../api/hourlyLeave'
import { getSiteVisitReviewCount } from '../../api/siteVisits'
import { COMPANY_FEATURE, useCompanyFeature } from '../../lib/companyFeatures'
import { ApprovalsProvider, useApprovals } from './approvals/ApprovalsContext'
import { screensFor } from './approvals/model'
import { displayRoleName, roleDefinitionName } from '../../lib/roleNames'
import {
  IconAlert,
  IconBell,
  IconBriefcase,
  IconBuilding,
  IconCalendar,
  IconCamera,
  IconChart,
  IconCheck,
  IconClipboard,
  IconClock,
  IconGift,
  IconHome,
  IconIdCard,
  IconLaptop,
  IconKey,
  IconLogout,
  IconMapPin,
  IconMenu,
  IconMoney,
  IconPhone,
  IconRefresh,
  IconShield,
  IconSun,
  IconSend,
  IconTable,
  IconPencil,
  IconUser,
  IconUsers,
  IconX,
} from '../../components/icons'

const ROLE_DOT: Record<string, string> = { Admin: '#F59E0B', Manager: '#7CB342' }

const PAGE_META: Record<string, { title: string; sub: string }> = {
  // Deliberately EMPTY — see the topbar below. The dashboard writes its own «İdarəetmə paneli»
  // heading, and the bar repeating it word for word two lines higher was the first thing anyone saw.
  '/admin/dashboard': { title: '', sub: '' },
  // EMPTY for the same reason as the dashboard's: the page writes its own «Bildirişlər» heading (with the way to its
  // settings), and the bar repeating it right above was the first thing on a phone.
  '/admin/notifications': { title: '', sub: 'İdarəetmə · bildirişlər' },
  '/admin/tenants': { title: 'Şirkətlər', sub: 'Bütün müştərilər — yarat, söndür, aç' },
  '/admin/tasks': { title: 'Tapşırıqlar', sub: 'Komandanın ortaq görüləcək işlər siyahısı' },
  '/admin/today': { title: 'Davamiyyət', sub: 'Gün seçin — bugün canlı, keçmiş günlərə də baxın' },
  '/admin/reports': { title: 'Hesabatlar', sub: 'Tarix aralığı üzrə statistika' },
  '/admin/announcements': { title: 'Elanlar', sub: 'Bütün işçilərə bildiriş göndər' },
  '/admin/birthdays': { title: 'Doğum günləri', sub: 'Bu ay doğum günü olan işçilər' },
  '/admin/tabel': { title: 'Aylıq tabel', sub: 'Günlər üzrə davamiyyət cədvəli — çap və Excel' },
  '/admin/daily-report': { title: 'Rəhbərlik hesabatı', sub: 'Gündəlik davamiyyət xülasəsi Telegram-a — PDF və link' },
  '/admin/my-leaves': { title: 'Məzuniyyət / İcazə', sub: 'Öz işçiləriniz üçün icazə və məzuniyyət' },
  // EMPTY like the dashboard's: the page writes its own «Saatlıq icazələr» heading beside its «+ İcazə yaz».
  '/admin/hourly-leaves': { title: '', sub: 'İdarəetmə · saatlıq icazələr' },
  // EMPTY like the dashboard's: the page writes its own «HR məlumatları» heading with what the figures mean.
  '/admin/hr': { title: '', sub: 'İşçilər · HR məlumatları' },
  '/admin/site-visits': { title: 'Ziyarət qeydləri', sub: 'İşçilərin qeyd etdiyi ziyarətlər — yer, selfi, qeyd və rəhbər qərarı' },
  '/admin/positions': { title: 'Vəzifələr', sub: 'İşçi əlavə edərkən seçilən vəzifələrin siyahısı' },
  '/admin/access': { title: 'Səlahiyyətlər', sub: 'Kimə hansı rol, harada — verilən hüquq növbəti açılışdan qüvvədədir' },
  '/admin/approvals': { title: 'Təsdiq mərkəzi', sub: 'Müraciətlər, qərarlar və onların tarixçəsi' },
  '/admin/approvals/operator': { title: 'Operator paneli', sub: 'Qərarınızı gözləyən müraciətlər, ən köhnəsi yuxarıda' },
  '/admin/approvals/branch': { title: 'Mənim filialım', sub: 'Yeni işçi müraciətləri və onların statusu' },
  '/admin/my-area': { title: 'Mənim sahəm', sub: 'Rollarınız, filiallarınız və paneldə sizə nəyin açıldığı' },
  '/admin/equipment': { title: 'Kompüter inventarizasiyası', sub: 'İT avadanlıqlarının siyahısı — kimdə nə var' },
  '/admin/schedules': { title: 'Növbələr', sub: 'Saatlar, iş günləri və rotasiya — bir dəfə qurulur, işçilərə təyin edilir' },
  '/admin/payroll': { title: 'Maaş', sub: 'Aylıq maaş − qayıb = ödəniləcək; Excel-ə çıxar' },
  '/admin/billing': { title: 'Abunəlik', sub: 'Paketiniz, aylıq məbləğ və ödəniş tarixçəsi' },
  '/admin/problems': { title: 'Problemlər', sub: 'Rədd edilmiş skanlar — kim, nə vaxt, niyə' },
  '/admin/shift-mismatch': { title: 'Növbə uyğunsuzluğu', sub: 'Faktiki iş saatı təyin olunmuş növbə ilə uyuşmayan işçilər' },
  '/admin/geofence-fit': { title: 'Radius uyğunsuzluğu', sub: 'Filialda dayanıb skan vura bilməyən işçilər' },
  '/admin/field-visits': { title: 'Sahə ziyarətləri', sub: 'Səyyar işçilər — tapşır, görülən işi və şəkli yoxla' },
  '/admin/open-records': { title: 'Çıxışı unudulan günlər', sub: 'Giriş edib çıxış etməyən günlər' },
  '/admin/self-corrections': { title: 'Öz düzəlişləri', sub: 'Öz gününə edilən düzəlişlər — səbəb və əvvəlki vaxtlarla' },
  '/admin/locations': { title: 'Filiallar', sub: 'Filial əlavə et / redaktə et' },
  '/admin/non-working-days': { title: 'Qeyri-iş günləri', sub: 'Bayram və istirahət günləri' },
  '/admin/leaves': { title: 'Məzuniyyət / İcazə', sub: 'Təsdiqlənmiş yoxluq qeydləri' },
  '/admin/employees': { title: 'İşçilər', sub: 'İşçilərin idarəsi və qeydiyyatı' },
  '/admin/bulk-invite': { title: 'Toplu əlavə', sub: 'Çoxlu işçini birdən əlavə et' },
  '/admin/device-changes': { title: 'Cihazlar', sub: 'Gözləyən tələblər və bağlı cihazlar' },
  '/admin/pin-resets': { title: 'PIN sıfırlama', sub: 'PIN-ini unudan işçilərin tələbləri' },
}

const MOBILE_BREAKPOINT = 680

/** The panel's frame, with the approval flow's answer (/api/approvals/me) beside the access one: the menu reads it
 *  to show the section only where it is switched on and concerns this person. */
export function AdminLayout() {
  return (
    <ApprovalsProvider>
      <AdminLayoutFrame />
    </ApprovalsProvider>
  )
}

function AdminLayoutFrame() {
  const { role, email, logout } = useAuth()
  const { access } = useAccess()
  const branding = useBranding()
  const location = useLocation()
  const enforced = access?.mode === 'Enforced'
  const isAdmin = enforced ? !!access?.companyAdmin : role === 'Admin'
  // Somebody whose panel comes only from a role in the new model — plain staff by today's role. Today's manager
  // stays today's manager after the switch (the model mirrors them), and so does an admin who is still the
  // Company administrator; a token admin the model no longer makes one is named by their roles instead.
  const modelOnly = role === 'Admin' ? enforced && !access?.companyAdmin : role !== 'Manager'
  // The bell and the shelf counts: today the admin's; in Enforced whoever holds «dashboard.view» — the server
  // narrows every count to the people they hold that line's right over.
  const hasActionItems = enforced ? !!access?.permissions.some((p) => p.key === 'dashboard.view') : isAdmin
  // The bell is also the way into one's own notification center, which anybody who may see attendance can have — a
  // branch manager in a company on today's roles included. Its «needs attention» half stays theirs who may read it.
  const hasBell = hasActionItems || (enforced
    ? !!access?.permissions.some((p) => p.key === 'attendance.view')
    : role === 'Manager')

  // Per-tenant plan switches. A hidden menu item is only cosmetic — the backend 403s these anyway
  // (see [RequireFeature]); this just stops offering a screen that would refuse.
  const payrollOn = useFeatureEnabled(FEATURE.Payroll)
  const announcementsOn = useFeatureEnabled(FEATURE.Announcements)
  // Opt-in modules: off unless the platform operator switched them on for this company (lib/companyFeatures).
  const hourlyLeaveOn = useCompanyFeature(COMPANY_FEATURE.HourlyLeave)
  const siteVisitsOn = useCompanyFeature(COMPANY_FEATURE.SiteVisits)
  const hrOn = useCompanyFeature(COMPANY_FEATURE.HrLeave)

  // The team board is no longer allowlisted — it is tenant-scoped, so every admin and manager of the
  // company shares theirs and sees no other. The /api/tasks/access probe it used to need is gone.
  const meta = PAGE_META[location.pathname]
    ?? (location.pathname.endsWith('/print-qr') ? { title: 'Çap üçün QR', sub: 'Filial üçün sabit kod' }
      : location.pathname.startsWith('/admin/employees/') ? { title: 'İşçi profili', sub: 'İşçinin tam məlumatı və əməliyyatlar' }
      : { title: 'Panel', sub: '' })

  const [sidebarOpen, setSidebarOpen] = useState(false)

  // Shelf counts for the rows that WAIT on the admin. Refetched on every navigation rather than on a
  // timer: approving a device request is itself a navigation, so the badge drops the moment the work
  // is done, and an idle tab doesn't poll. A failed fetch just means no badges — never an error.
  const [badges, setBadges] = useState<SidebarBadges | null>(null)
  useEffect(() => {
    if (!hasBell) return
    void getSidebarBadges().then((r) => {
      if (r.status === 200 && r.data && 'deviceChanges' in r.data) setBadges(r.data)
    }).catch(() => {})
  }, [hasBell, location.pathname])

  // The hourly-leave queue's count, fetched the same way — on navigation, never on a timer — and only where the
  // company has the module and this person may open its page, so nobody else pays a request for it.
  const hourlyLeaveVisible = hourlyLeaveOn && canOpen('hourly-leaves', role, access)
  const [hourlyPending, setHourlyPending] = useState<number | undefined>(undefined)
  useEffect(() => {
    if (!hourlyLeaveVisible) {
      setHourlyPending(undefined)
      return
    }
    let live = true
    void getHourlyLeavePendingCount().then((r) => {
      if (live && r.status === 200 && r.data && 'count' in r.data) setHourlyPending(r.data.count)
    }).catch(() => {})
    return () => { live = false }
  }, [hourlyLeaveVisible, location.pathname])

  // Site visits waiting on a decision — the same way: on navigation, and only for whoever may open the page.
  const siteVisitsVisible = siteVisitsOn && canOpen('site-visits', role, access)
  const [visitsToReview, setVisitsToReview] = useState<number | undefined>(undefined)
  useEffect(() => {
    if (!siteVisitsVisible) {
      setVisitsToReview(undefined)
      return
    }
    let live = true
    void getSiteVisitReviewCount().then((r) => {
      if (live && r.status === 200 && r.data && 'count' in r.data) setVisitsToReview(r.data.count)
    }).catch(() => {})
    return () => { live = false }
  }, [siteVisitsVisible, location.pathname])

  // The approval section's screens this person has. Empty while the switch is off or no area concerns them: then the
  // three rows below are left out of the menu, whatever the role table says.
  const approvals = useApprovals()
  const approvalScreens = screensFor(approvals.view)
  const approvalPath: Record<string, 'center' | 'operator' | 'branch'> = {
    '/admin/approvals': 'center', '/admin/approvals/operator': 'operator', '/admin/approvals/branch': 'branch',
  }
  const { reload: reloadApprovals } = approvals
  // A decision is a navigation away and back: the queue's count follows without a timer.
  useEffect(() => {
    if (location.pathname.startsWith('/admin/approvals')) reloadApprovals()
  }, [location.pathname, reloadApprovals])

  const badgeFor: Record<string, number | undefined> = {
    '/admin/approvals/operator': approvals.view.queueCount,
    '/admin/device-changes': badges?.deviceChanges,
    '/admin/pin-resets': badges?.pinResets,
    '/admin/hourly-leaves': hourlyPending,
    '/admin/site-visits': visitsToReview,
    '/admin/open-records': badges?.openRecords,
    '/admin/tasks': badges?.overdueTasks,
    // A face that did not verify is a flag only if somebody sees it — the count sits on the row.
    '/admin/today': badges?.suspiciousToday,
  }

  // Close the drawer on every navigation, and if the window is resized past the mobile
  // breakpoint while it happens to be open (e.g. rotating a tablet, or a resizable dev window).
  useEffect(() => setSidebarOpen(false), [location.pathname])
  useEffect(() => {
    function onResize() {
      if (window.innerWidth > MOBILE_BREAKPOINT) setSidebarOpen(false)
    }
    window.addEventListener('resize', onResize)
    return () => window.removeEventListener('resize', onResize)
  }, [])

  // A Manager now reaches most of this, narrowed to their own branches by the API rather than by the
  // menu — the rule the owner set: "hər menecer ancaq və ancaq özünə aid şeyləri görsün". What stays
  // Admin-only is what is COMPANY-wide and cannot be narrowed to one branch: the full staff list,
  // leave for anyone, the job catalogue, holidays, branches, and announcements to everybody.
  //
  // Grouped by CADENCE, not by feature: what an admin opens every morning sits at the top, what
  // they open once a month sits at the bottom, and the section label answers "where would that be?"
  // without reading nineteen rows. A section whose every row is filtered out (role, tenant flag)
  // disappears with them — an empty heading would just be new clutter.
  //
  // Foto Audit stays hidden on purpose (see the removed route's note in App.tsx); "Toplu əlavə"
  // lives inside the employees page's add flow; the platform-operator screens moved to the separate
  // console on admin.qrlog.az.
  const sections: { title: string | null; links: { to: string; label: string; Icon: typeof IconHome }[] }[] = [
    {
      title: null, // the everyday landing screens need no caption over them
      links: [
        // Their landing page, on top, for somebody the old roles do not know; for everybody else it sits
        // under Tənzimləmələr beside Səlahiyyətlər.
        ...(modelOnly ? [{ to: '/admin/my-area', label: 'Mənim sahəm', Icon: IconUser }] : []),
        { to: '/admin/dashboard', label: 'İdarəetmə paneli', Icon: IconHome },
        { to: '/admin/tasks', label: 'Tapşırıqlar', Icon: IconCheck },
        ...(announcementsOn ? [{ to: '/admin/announcements', label: 'Elanlar', Icon: IconBell }] : []),
      ],
    },
    {
      title: 'Davamiyyət',
      links: [
        { to: '/admin/today', label: 'Bugünkü davamiyyət', Icon: IconClipboard },
        // Admin + Manager (no gate) — the endpoints enforce the role.
        { to: '/admin/field-visits', label: 'Sahə ziyarətləri', Icon: IconMapPin },
        // Opt-in: a site visit recorded by the visitor (position + live selfie) — apart from the field tasks above. Its own
        // icon: two pins one under the other, «Sahə ziyarətləri» and «Ziyarət qeydləri», read as the same screen twice.
        ...(siteVisitsOn ? [{ to: '/admin/site-visits', label: 'Ziyarət qeydləri', Icon: IconCamera }] : []),
        { to: '/admin/problems', label: 'Problemlər', Icon: IconAlert },
        // Manager too, and scoped to their branches by the endpoint: a wrong shift is fixed by
        // whoever knows when the crew actually works, which is the branch manager.
        { to: '/admin/shift-mismatch', label: 'Növbə uyğunsuzluğu', Icon: IconClock },
        // Same idea as the row above it, for the other silent misconfiguration: a site whose GPS
        // circle refuses people who are standing at it.
        { to: '/admin/geofence-fit', label: 'Radius uyğunsuzluğu', Icon: IconMapPin },
        // Manager too: AdminMissedCheckoutController is [Authorize(Roles = "Admin,Manager")] and has
        // been since it was written — the menu was the only thing hiding it, so branch managers could
        // not close their own staff's open days and had to ask an admin for every one.
        { to: '/admin/open-records', label: 'Çıxışı unudulan günlər', Icon: IconClock },
      ],
    },
    {
      title: 'Hesabat',
      links: [
        { to: '/admin/reports', label: 'Hesabat', Icon: IconChart },
        { to: '/admin/tabel', label: 'Aylıq tabel', Icon: IconTable },
        { to: '/admin/daily-report', label: 'Rəhbərlik hesabatı', Icon: IconSend },
        { to: '/admin/self-corrections', label: 'Öz düzəlişləri', Icon: IconPencil },
        ...(payrollOn ? [{ to: '/admin/payroll', label: 'Maaş', Icon: IconMoney }] : []),
      ],
    },
    {
      title: 'İşçilər',
      links: [
        // One staff list and one leave register for admins and managers alike since Phase 4 — what each
        // of them sees in it is the server's answer for them.
        { to: '/admin/employees', label: 'İşçilər', Icon: IconUsers },
        // The HR card's list (HR Faza 1A) — the company administrator's, where the HR module is switched on.
        ...(hrOn ? [{ to: '/admin/hr', label: 'HR məlumatları', Icon: IconIdCard }] : []),
        { to: '/admin/leaves', label: 'Məzuniyyət / İcazə', Icon: IconSun },
        { to: '/admin/schedules', label: 'Növbələr', Icon: IconRefresh },
        { to: '/admin/positions', label: 'Vəzifələr', Icon: IconBriefcase },
        { to: '/admin/equipment', label: 'Kompüter inventarizasiyası', Icon: IconLaptop },
        { to: '/admin/birthdays', label: 'Doğum günləri', Icon: IconGift },
      ],
    },
    {
      // The inbox screens: rows that WAIT for the admin, as opposed to screens they go look at.
      title: 'Müraciətlər',
      links: [
        // Change requests: shown only where the approval flow is switched on (see approvalScreens above).
        { to: '/admin/approvals/operator', label: 'Operator paneli', Icon: IconClipboard },
        { to: '/admin/approvals', label: 'Təsdiq mərkəzi', Icon: IconCheck },
        { to: '/admin/approvals/branch', label: 'Mənim filialım', Icon: IconBuilding },
        { to: '/admin/device-changes', label: 'Cihazlar', Icon: IconPhone },
        { to: '/admin/pin-resets', label: 'PIN sıfırlama', Icon: IconKey },
        ...(hourlyLeaveOn ? [{ to: '/admin/hourly-leaves', label: 'Saatlıq icazələr', Icon: IconClock }] : []),
      ],
    },
    {
      title: 'Tənzimləmələr',
      links: [
        // A manager sees and edits the branches they manage — they are the one who knows where the
        // poster hangs and how wide the yard is. Creating and deleting stays with the admin.
        { to: '/admin/locations', label: 'Filiallar', Icon: IconBuilding },
        { to: '/admin/non-working-days', label: 'Qeyri-iş günləri', Icon: IconCalendar },
        // Admins, and — the one page the new model opens before the switch — whoever holds the right to
        // see assignments: a structure operator making their own timekeepers.
        { to: '/admin/access', label: 'Səlahiyyətlər', Icon: IconShield },
        ...(!modelOnly ? [{ to: '/admin/my-area', label: 'Mənim sahəm', Icon: IconUser }] : []),
        // What the company pays for the product, and whether it is settled. Admin only — a manager
        // runs a branch, not the contract.
        { to: '/admin/billing', label: 'Abunəlik', Icon: IconMoney },
      ],
    },
  ]
    // Every row is checked against the SAME table the router uses, so a link can no longer outlive
    // the route behind it. That is not hypothetical: seven rows were opened here while the routes
    // stayed shut, and for two commits a manager tapped them and was silently bounced back to the
    // today board — indistinguishable, from their side, from a mis-tap. Since Phase 4 the table is the
    // ONLY place a row is decided — the role conditions that used to sit in this array are gone.
    .map((s) => ({
      ...s,
      links: s.links.filter((l) => canOpen(l.to.replace('/admin/', ''), role, access)
        && (!(l.to in approvalPath) || approvalScreens.includes(approvalPath[l.to]))),
    }))
    .filter((s) => s.links.length > 0)

  // What the person's new role will open once the company switches — shown, greyed, rather than hidden,
  // so a timekeeper sees why their menu is short today and what it will hold.
  const later = pagesAfterSwitch(role, access)
  // A module the company does not have is not «coming after the switch» either.
  const laterPages = PANEL_PAGES.filter((p) => p.menu !== false && later.has(p.path)
    && (p.path !== 'hourly-leaves' || hourlyLeaveOn)
    && (p.path !== 'site-visits' || siteVisitsOn)
    && (p.path !== 'hr' || hrOn))
  // Their roles' names under the e-mail, for somebody the old two labels do not describe.
  // Shown in English under the owner's hierarchy (lib/roleNames): the server's displayRole for the person, or
  // the names of their roles for somebody today's two roles do not describe.
  const roleLabel = modelOnly
    ? [...new Set((access?.assignments ?? [])
        .map((a) => roleDefinitionName(a.roleName, a.template, !!access?.roleHierarchy)).filter(Boolean))].join(', ') || 'Panel'
    : displayRoleName(access?.displayRole, role)

  return (
    <div className="app">
      {sidebarOpen && <div className="sidebar-overlay" onClick={() => setSidebarOpen(false)} />}

      <aside className={`sidebar${sidebarOpen ? ' open' : ''}`}>
        <div className="sidebar-logo">
          <div className="logo-mark">
            <BrandLogo size={34} />
          </div>
          {/* Same as the login screen: on app.qrlog.az there is no company to name, and the fallback
              printed "Davamiyyət" straight above "Davamiyyət sistemi". With no name, the mark and the
              one line say it. */}
          <div className="logo-text">
            {branding.displayName && <div className="t1">{branding.displayName}</div>}
            <div className="t2">Davamiyyət sistemi</div>
          </div>
        </div>

        <div className="sidebar-role">
          <div className="role-badge">
            <span className="role-dot" style={{ background: ROLE_DOT[role ?? ''] ?? '#7CB342' }} />
            <div>
              <div className="role-name">{email ?? '—'}</div>
              <div className="role-area">{roleLabel}</div>
            </div>
          </div>
        </div>

        <nav className="sidebar-nav">
          {sections.map((section, i) => (
            <div key={section.title ?? `s${i}`} className="nav-section">
              {section.title && <div className="nav-section-title">{section.title}</div>}
              {section.links.map(({ to, label, Icon }) => (
                <NavLink key={to} to={to} end={to === '/admin/approvals'} className={({ isActive }) => `nav-item${isActive ? ' active' : ''}`}>
                  <Icon />
                  <span className="nav-label">{label}</span>
                  {(badgeFor[to] ?? 0) > 0 && (
                    <span className="nav-badge">{badgeFor[to]! > 99 ? '99+' : badgeFor[to]}</span>
                  )}
                </NavLink>
              ))}
            </div>
          ))}
          {laterPages.length > 0 && (
            <div className="nav-section nav-later">
              <div className="nav-section-title">Keçiddən sonra açılacaq</div>
              {laterPages.map((p) => (
                <div key={p.path} className="nav-item disabled" title="Rolunuz bunu əhatə edir — şirkət yeni qaydaya keçəndə açılacaq">
                  <span className="nav-label">{p.label}</span>
                </div>
              ))}
            </div>
          )}
        </nav>

        <div className="sidebar-footer">
          {/* Admins/managers also clock in and out themselves — one tap over to the employee shell
              (scan lives behind its centre button). Without this they'd have to type the URL.
              Hidden while impersonating: this link is how an operator would end up scanning a poster
              as the customer's admin, with their own face. See ImpersonationBoundary. */}
          {!getImpersonation() && (
            <Link to="/home" className="nav-item" style={{ color: 'var(--c400)' }}>
              <IconPhone />
              İşçi rejimi (skan)
            </Link>
          )}
          <button
            onClick={logout}
            className="nav-item"
            style={{ color: 'var(--c400)' }}
          >
            <IconLogout />
            Çıxış
          </button>
        </div>
      </aside>

      <main className="main">
        <div className="topbar">
          <div style={{ display: 'flex', alignItems: 'center', gap: 12, minWidth: 0 }}>
            <button
              className="hamburger-btn"
              onClick={() => setSidebarOpen((v) => !v)}
              aria-label={sidebarOpen ? 'Menyunu bağla' : 'Menyunu aç'}
            >
              {sidebarOpen ? <IconX /> : <IconMenu />}
            </button>
            <div style={{ minWidth: 0 }}>
              {/* Where a page names itself (the dashboard does, under its own live pill), the bar
                  states the CONTEXT instead of repeating the name: which company you are looking at,
                  which is the one thing an operator switching between five of them needs on screen. */}
              {meta.title
                ? <>
                    <div className="topbar-title">{meta.title}</div>
                    <div className="topbar-sub">{meta.sub}</div>
                  </>
                : <>
                    <div className="topbar-title">{branding.displayName ?? 'Şirkət'}</div>
                    <div className="topbar-sub">{meta.sub || 'İdarəetmə · canlı davamiyyət'}</div>
                  </>}
            </div>
          </div>
          <div className="topbar-right">{hasBell && <NotificationBell actionItems={hasActionItems} />}</div>
        </div>
        <div className="content">
          <Outlet />
        </div>
      </main>
    </div>
  )
}
