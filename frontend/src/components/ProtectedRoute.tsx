import { Navigate, useLocation } from 'react-router-dom'
import { getImpersonation } from '../api/client'
import type { ReactNode } from 'react'
import { useAuth } from '../auth/AuthContext'
import { isIosApp } from '../lib/host'

/** Guards a route: unauthenticated users are sent to /login, remembering where they were headed. */
/** The employee shell — where somebody records their own attendance. Mirrors ImpersonationBoundary. */
const EMPLOYEE_ONLY = ['/home', '/scan', '/field', '/stats', '/history', '/vote', '/menu', '/notifications']

export function ProtectedRoute({ children }: { children: ReactNode }) {
  const { isAuthenticated, mustChangePin } = useAuth()
  const location = useLocation()
  if (!isAuthenticated) {
    // With the query string: a link that carries something in it must survive
    // the detour through login, or the employee returns to a page that no longer knows why it opened.
    return <Navigate to="/login" state={{ from: location.pathname + location.search }} replace />
  }
  // Account still on a temporary PIN — force the "set your PIN" screen before anything else.
  if (mustChangePin && location.pathname !== '/set-pin') {
    return <Navigate to="/set-pin" replace />
  }
  // An operator impersonating a customer's admin has no business on the employee side: a check-in
  // there would be filed under the borrowed admin, with the operator's face in it, and would become
  // that person's face-audit baseline. The server refuses those writes outright (ImpersonationBoundary
  // — it is the rule, this is only the door), but a screen that opens a camera and then fails on save
  // is worse than one that never opens. Every protected screen passes through here, so the list lives
  // in one place.
  if (getImpersonation() && EMPLOYEE_ONLY.some((p) => location.pathname.startsWith(p))) {
    // The iPhone app has no admin panel (App.tsx sends /admin back to /home there), so the usual
    // redirect would bounce between the two for ever. Stop on this notice instead; the guard itself —
    // no employee screen for an impersonation session — stays exactly as strict. The banner at the top
    // of the app still offers «Çıx».
    if (isIosApp()) {
      return (
        <p role="alert" className="mx-auto max-w-sm px-6 py-16 text-center text-sm text-slate-700">
          Bu dəstək sessiyası iPhone tətbiqində açılmır. Yuxarıdakı «Çıx» düyməsi ilə sessiyadan çıxın.
        </p>
      )
    }
    return <Navigate to="/admin" replace />
  }
  return <>{children}</>
}
