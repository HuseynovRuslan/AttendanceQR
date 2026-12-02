import { Navigate, Route, Routes, useSearchParams } from 'react-router-dom'
import { OperatorLayout } from './OperatorLayout'
import { BillingPage } from './BillingPage'
import { HealthPage } from './HealthPage'
import { GlobalAnnouncementsPage } from './GlobalAnnouncementsPage'
import { TeamPage } from './TeamPage'
import { TenantsListPage } from './tenants/TenantsListPage'
import { NewTenantPage } from './tenants/NewTenantPage'
import { TenantDetailPage } from './tenants/TenantDetailPage'
// «İstifadəçilər» and «Audit» were tabs of the old TenantsPage; the operator shell routes them as pages.
import { SuperAudit, SuperUsers } from '../admin/TenantsPage'
// İcmal is the group board itself: the companies, their people and their sites.
import { GroupBoardPage } from '../hq/GroupBoardPage'
import { PaperRosterPage } from '../hq/PaperRosterPage'

/**
 * Routing for the platform operator console (admin.qrlog.az). Rendered only on the operator host and
 * only for an authenticated operator who is NOT impersonating (see App.tsx — while impersonating, the
 * operator holds a tenant token and the normal tenant routes take over).
 */
export function OperatorRoutes() {
  return (
    <Routes>
      <Route element={<OperatorLayout />}>
        <Route index element={<GroupBoardPage embedded />} />
        <Route path="paper-roster" element={<PaperRosterPage />} />
        <Route path="tenants" element={<TenantsListPage />} />
        <Route path="tenants/new" element={<NewTenantPage />} />
        <Route path="tenants/:id" element={<TenantDetailPage />} />
        <Route path="health" element={<HealthPage />} />
        <Route path="billing" element={<BillingPage />} />
        <Route path="announcements" element={<GlobalAnnouncementsPage />} />
        <Route path="team" element={<TeamPage />} />
        <Route path="users" element={<UsersRoute />} />
        <Route path="audit" element={<SuperAudit />} />
      </Route>
      {/* Unknown path (incl. leftover tenant-admin URLs like /admin/tenants) → the İcmal home. */}
      <Route path="*" element={<Navigate to="/" replace />} />
    </Routes>
  )
}

/** «İstifadəçilər», opened by the global search with a person already chosen (/users?q=…). The key remounts it
 *  when a second search lands on the same screen. */
function UsersRoute() {
  const [params] = useSearchParams()
  const q = params.get('q') ?? ''
  return <SuperUsers key={q} initialQuery={q} />
}
