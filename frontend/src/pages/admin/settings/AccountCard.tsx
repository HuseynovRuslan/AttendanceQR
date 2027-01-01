import { useState } from 'react'
import type { MyAccess } from '../../../api/me'
import { useAuth } from '../../../auth/AuthContext'
import { useBranding } from '../../../branding/BrandingContext'
import { IconKey, IconLogout } from '../../../components/icons'
import type { Role } from '../../../lib/jwt'
import { panelRoleName } from '../../../lib/roleNames'
import { ChangePinDialog } from './ChangePinDialog'

export function AccountCard({ role, access, isVisiting }: { role: Role | null; access: MyAccess | null; isVisiting: boolean }) {
  const { email, logout } = useAuth()
  const { displayName } = useBranding()
  const [isChangingPin, setIsChangingPin] = useState(false)
  const [isPinChanged, setIsPinChanged] = useState(false)

  return (
    <section className="card card-pad" aria-labelledby="set-account">
      <h2 className="card-title" id="set-account">Hesab</h2>
      <div className="set-title set-email">{email ?? '—'}</div>
      <div className="set-hint">{[panelRoleName(role, access), displayName].filter(Boolean).join(' · ')}</div>
      <div className="set-buttons set-account-buttons">
        {!isVisiting && <button type="button" className="btn" onClick={() => { setIsPinChanged(false); setIsChangingPin(true) }}><IconKey /> PIN-i dəyiş</button>}
        <button type="button" className="btn" data-words="Hesabdan çıxış" onClick={logout}><IconLogout />Çıxış</button>
      </div>
      {isVisiting && <p className="set-hint">Dəstək girişində PIN və bildirişlər dəyişdirilmir.</p>}
      <p role="status" className="set-done">{isPinChanged && 'PIN-iniz dəyişdirildi'}</p>
      {isChangingPin && <ChangePinDialog onClose={() => setIsChangingPin(false)} onChanged={() => setIsPinChanged(true)} />}
    </section>
  )
}
