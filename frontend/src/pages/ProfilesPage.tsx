import { useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { useAuth } from '../auth/AuthContext'
import { clearProfiles, listProfiles, removeProfile } from '../lib/profiles'
import { allScans } from '../lib/offlineQueue'
import { dropAvatar } from '../lib/avatar'
import { Avatar } from '../components/Avatar'
import { SubPageHeader } from '../components/SubPageHeader'
import { IconCheck, IconLogout, IconX } from '../components/icons'

/**
 * Managing the accounts saved on one handset — the crew phone.
 *
 * Switching between them does NOT happen here; that lives in the sheet behind the identity card,
 * because it is done thirty times in the ten minutes before a shift and cannot cost a screen each
 * time. What is left is the slow, deliberate half: taking somebody off the phone. It is kept apart
 * on purpose — a delete control sitting beside a switch control, tapped in a hurry by somebody
 * holding a phone for a queue of people, is how the wrong one gets hit.
 */
/** How many of this person's scans still wait in the phone's queue (0 when the queue cannot be read). */
async function pendingScansOf(employeeId: string): Promise<number> {
  try {
    return (await allScans()).filter((s) => s.employeeId === employeeId).length
  } catch {
    return 0
  }
}

/** The question asked before a profile with waiting scans is taken off the phone. */
function removeWarning(name: string, waiting: number): string {
  return `${name} hesabının telefonda ${waiting} göndərilməmiş skanı var. Hesabı silsəniz, bu skanlar o, bu telefonda `
    + 'yenidən daxil olana qədər göndərilə bilməyəcək (30 gündən sonra vaxtı keçir). Əvvəlcə internetə qoşulub tətbiqi '
    + 'açın — skanlar göndəriləcək. Yenə də silinsin?'
}

export function ProfilesPage() {
  const { employeeId, switchProfile } = useAuth()
  const [profiles, setProfiles] = useState(() => listProfiles())
  const navigate = useNavigate()

  return (
    <div className="min-h-screen bg-slate-50">
      <SubPageHeader title="Telefondakı hesablar" />

      <div className="flex flex-col gap-4 p-4">
        <p className="text-sm text-slate-500">
          Bu telefonda saxlanmış hesablar. Silmək heç nəyi itirmir — işçinin hesabı, qeydləri və cihaz
          bağlaması yerində qalır, nömrə və PIN ilə yenidən əlavə etmək olar.
        </p>

        <div className="divide-y divide-slate-100 overflow-hidden rounded-3xl border border-slate-100 bg-white shadow-sm">
          {profiles.map((p) => {
            const active = p.employeeId === employeeId
            return (
              <div key={p.employeeId} className="flex items-center gap-3 p-3">
                <button
                  type="button"
                  onClick={() => !active && switchProfile(p.employeeId)}
                  className="flex min-w-0 flex-1 items-center gap-3 text-left"
                >
                  <Avatar
                    employeeId={p.employeeId}
                    name={p.name}
                    size={44}
                    className={active ? 'ring-2 ring-blue-600 ring-offset-2' : ''}
                  />
                  <span className="min-w-0">
                    <span className="block truncate font-semibold text-slate-900">{p.name}</span>
                    <span className="block text-xs text-slate-400">
                      {active ? 'Bu hesabdasınız' : 'Keçmək üçün toxunun'}
                    </span>
                  </span>
                </button>

                {active ? (
                  <span className="flex h-8 w-8 items-center justify-center rounded-full bg-blue-50 text-blue-600">
                    <IconCheck className="h-5 w-5" />
                  </span>
                ) : (
                  <button
                    type="button"
                    aria-label={`${p.name} hesabını sil`}
                    onClick={async () => {
                      // No confirm dialog as a rule: nothing on the server is touched, and re-adding costs
                      // twenty seconds. The one exception is a profile whose scans still wait on this phone:
                      // without its account they cannot be sent until that person signs in here again, and
                      // after thirty days they expire (08.12.2026 — no real scan is lost in silence).
                      const waiting = await pendingScansOf(p.employeeId)
                      if (waiting > 0 && !window.confirm(removeWarning(p.name, waiting))) return
                      removeProfile(p.employeeId)
                      // Their face goes with their account. Leaving it behind would keep a picture of
                      // somebody who is no longer on this phone, in storage nothing else will ever
                      // come looking through.
                      dropAvatar(p.employeeId)
                      setProfiles(listProfiles())
                    }}
                    className="flex h-8 w-8 shrink-0 items-center justify-center rounded-full text-slate-300 transition active:bg-slate-100"
                  >
                    <IconX className="h-5 w-5" />
                  </button>
                )}
              </div>
            )
          })}

          {profiles.length === 0 && (
            <div className="p-4 text-sm text-slate-400">Hələ saxlanmış hesab yoxdur.</div>
          )}
        </div>

        {profiles.length > 1 && (
          <button
            type="button"
            onClick={async () => {
              // This one DOES ask. Clearing the list on a crew phone means every worker signs in by
              // PIN again, one at a time, and the PINs are the thing the holder does not have. And it
              // says how many of their scans would be left unsendable on the phone.
              const others = profiles.filter((x) => x.employeeId !== employeeId)
              const waiting = (await Promise.all(others.map((x) => pendingScansOf(x.employeeId)))).reduce((a, b) => a + b, 0)
              const scans = waiting > 0
                ? ` Bu hesabların telefonda ${waiting} göndərilməmiş skanı var — onlar həmin işçilər bu telefonda yenidən daxil olana qədər göndərilə bilməyəcək.`
                : ''
              if (!window.confirm(`Bütün saxlanmış hesablar silinsin? Hər kəs yenidən PIN ilə daxil olmalı olacaq.${scans}`)) return
              clearProfiles()
              navigate('/menu')
            }}
            className="flex items-center gap-3 rounded-3xl border border-red-100 bg-white p-4 font-semibold text-red-600 shadow-sm transition active:scale-[0.99]"
          >
            <span className="flex h-9 w-9 items-center justify-center rounded-full bg-red-50">
              <IconLogout className="h-5 w-5" />
            </span>
            Bütün hesabları sil
          </button>
        )}
      </div>
    </div>
  )
}
