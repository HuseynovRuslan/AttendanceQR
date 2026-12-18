import {
  createContext,
  useContext,
  useEffect,
  useMemo,
  useState,
  type ReactNode,
} from 'react'
import { createPortal } from 'react-dom'
import { useNavigate } from 'react-router-dom'
import { clearToken, getToken, setToken, setUnauthorizedHandler } from '../api/client'
import { decodeJwt, roleHome, type Role } from '../lib/jwt'
import { listProfiles, rememberCurrent, removeProfile, type SavedProfile } from '../lib/profiles'
import { getMyProfile } from '../api/attendance'
import { resyncPushForToken } from '../lib/push'
import { finishSwitch, watchAccountChanges } from '../lib/switchReload'

interface AuthState {
  token: string | null
  isAuthenticated: boolean
  role: Role | null
  /** The signed-in employee's own id — lets a screen tell "this row is me" apart from everyone else
   *  (e.g. the admin employee form, which must not let you switch yourself off). */
  employeeId: string | null
  email: string | null
  /** True while the account is still on a temporary PIN — the app forces the "set your PIN" screen. */
  mustChangePin: boolean
  saveToken: (token: string) => void
  logout: () => void
  /** Other accounts saved on this device — the crew phone. Empty on an ordinary personal phone. */
  profiles: SavedProfile[]
  /** Put another saved account into the active slot and reload the app — after any scan still on its way, with the
   *  screen covered until then. */
  switchProfile: (employeeId: string) => void
}

const AuthContext = createContext<AuthState | undefined>(undefined)

export function AuthProvider({ children }: { children: ReactNode }) {
  const [token, setTokenState] = useState<string | null>(() => getToken())
  // Re-read on every token change rather than held as state of its own: a profile added on another
  // screen has to be visible here without a second source of truth to keep in step.
  const profiles = useMemo(() => listProfiles(), [token])
  const navigate = useNavigate()
  // The account a switch is waiting to open (lib/switchReload), named on the screen that covers the app until then.
  const [switchingTo, setSwitchingTo] = useState<string | null>(null)

  useEffect(() => {
    const owner = token && decodeJwt(token)?.sub
    if (!owner) return
    return watchAccountChanges(() => {
      const active = decodeJwt(getToken() ?? '')
      if (active?.sub === owner) return null
      return active?.sub ? roleHome(active.role) : '/login'
    })
  }, [token])

  useEffect(() => {
    // A device's push subscription belongs to the session that registered it, so a new token (sign-in,
    // PIN change, another account) re-registers it — once per token, in the background. See lib/push.ts.
    void resyncPushForToken(token)
  }, [token])

  useEffect(() => {
    // A 401 from an authenticated call: the token it went out with is dead (see api/client).
    setUnauthorizedHandler((_dead, sessionEnded) => {
      // Somebody else's token died — a request of A's answered after the phone moved on to B, or a saved profile's
      // own (the offline drain): B stays signed in, on the screen B is on, and the saved list is left as it is, as it
      // always was for a saved profile. Dropping rows on a 401 nobody saw would empty every crew phone's list within a
      // minute the day the server refuses tokens it should not (a key change, a deploy gone wrong).
      if (!sessionEnded) return
      // The active token was refused: back to the login screen. Its row in the saved list stays, as it in fact always
      // has. This handler used to try to drop the row, but read the token with getToken() after the client had
      // cleared it, so it never removed anything. Making that removal work now would change what production does, and
      // for the worse on the server's 401s that end on their own (TenantSuspended, AccountDeactivated, Program.cs):
      // with the row kept, one tap brings the person back once it is over; without it, they type a PIN at the poster.
      setTokenState(null)
      navigate('/login', { replace: true })
    })
  }, [navigate])

  const value = useMemo<AuthState>(() => {
    const claims = token ? decodeJwt(token) : null

    return {
      token,
      isAuthenticated: token !== null,
      role: claims?.role ?? null,
      employeeId: claims?.sub ?? null,
      email: claims?.email ?? null,
      mustChangePin: claims?.mcp === '1',
      saveToken: (t: string) => {
        setToken(t)
        setTokenState(t)
        // Remember this account on the device, so whoever sets a crew phone up can always get back to
        // their own login without retyping a PIN. The name is not in the JWT — only an id and an
        // email — and a switcher listing raw ids would be unusable, so it is fetched once here.
        //
        // Failure is not handled because there is nothing to handle: an account still on a temporary
        // PIN is refused this endpoint until it picks one, and saveToken runs again with the fresh
        // token the moment it does. rememberCurrent itself declines to store operator and
        // impersonation tokens.
        void getMyProfile().then((r) => {
          if (r.status === 200 && r.data && 'fullName' in r.data) rememberCurrent(r.data.fullName, t)
        })
      },
      logout: () => {
        // "Sign out of THIS account", the way it reads on the button. The other saved profiles stay —
        // wiping a crew phone's whole list because one worker tapped the red button would strand
        // twenty-nine people who had nothing to do with it. Removing a single profile is offered
        // explicitly in the switcher; clearing them all is offered there too.
        const sub = claims?.sub
        if (sub) removeProfile(sub)
        clearToken()
        setTokenState(null)
        navigate('/login', { replace: true })
      },
      profiles,
      switchProfile: (employeeId: string) => {
        const next = listProfiles().find((p) => p.employeeId === employeeId)
        if (!next) return
        // A FULL RELOAD, not a state update. Every screen in the app holds data belonging to whoever
        // was signed in — today's check-in card, the queued-scan badge, a half-loaded profile — and on
        // a crew phone the next person walks straight to the poster and taps. Carrying one worker's
        // rendered state into another worker's session is the kind of bug that gets discovered as a
        // wrong attendance record a week later, so the cheap, total answer is to start clean.
        //
        // Landing is by role: these are almost always workers, but the person who set the phone up
        // may well be an admin, and dropping them on the employee home would look like a demotion.
        //
        // With a scan of the person leaving still on its way, the token and the reload both wait for it, and the
        // screen is covered meanwhile: the app stays wholly theirs until it is wholly the next person's, and nobody
        // can tap into a half-switched one (a visit filed by React's id under the other account, a sign-out of both).
        const waits = finishSwitch(roleHome(decodeJwt(next.token)?.role), () => setToken(next.token))
        if (waits) setSwitchingTo(next.name)
      },
    }
  }, [token, navigate, profiles])

  return (
    <AuthContext.Provider value={value}>
      {children}
      {switchingTo !== null && createPortal(<SwitchPending name={switchingTo} />, document.body)}
    </AuthContext.Provider>
  )
}

/**
 * Covers the whole app while a switch waits for a scan or a site visit of the person leaving (lib/switchReload). Until
 * the reload, every screen still belongs to that person, so nothing under it may be used: not by a tap, and not by
 * the keyboard either — the app under it is made inert (the cover lives outside it, on the page itself). It never
 * stays: the reload comes when the send ends, or after a minute at most.
 */
function SwitchPending({ name }: { name: string }) {
  useEffect(() => {
    const app = document.getElementById('root')
    app?.setAttribute('inert', '')
    return () => app?.removeAttribute('inert')
  }, [])
  return (
    <div
      role="alertdialog"
      aria-modal="true"
      aria-labelledby="switch-pending-title"
      aria-describedby="switch-pending-text"
      tabIndex={-1}
      ref={(el) => el?.focus()}
      className="fixed inset-0 z-[10000] flex items-center justify-center bg-slate-900/70 p-6 outline-none"
    >
      <div className="w-full max-w-sm rounded-3xl bg-white p-6 text-center shadow-2xl">
        <span className="mx-auto block h-8 w-8 animate-spin rounded-full border-[3px] border-slate-200 border-t-blue-600" aria-hidden="true" />
        <h2 id="switch-pending-title" className="mt-4 break-words text-lg font-bold text-slate-900">
          {name} hesabına keçilir
        </h2>
        <p id="switch-pending-text" className="mt-2 text-[15px] leading-relaxed text-slate-600">
          Əvvəlki hesabın skanı və ya ziyarəti hələ göndərilir. Bitən kimi tətbiq yenidən açılacaq.
        </p>
      </div>
    </div>
  )
}

// eslint-disable-next-line react-refresh/only-export-components
export function useAuth(): AuthState {
  const ctx = useContext(AuthContext)
  if (!ctx) throw new Error('useAuth must be used within AuthProvider')
  return ctx
}
