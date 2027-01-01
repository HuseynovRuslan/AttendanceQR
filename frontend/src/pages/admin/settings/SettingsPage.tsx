import { useEffect } from 'react'
import { useLocation } from 'react-router-dom'
import { getImpersonation } from '../../../api/client'
import { useAccess } from '../../../auth/AccessContext'
import { useAuth } from '../../../auth/AuthContext'
import { AccountCard } from './AccountCard'
import { CompanyCard } from './CompanyCard'
import { ComfortCard } from './ComfortCard'
import { NotificationsCard } from './NotificationsCard'
import './settings.css'

/** «Ayarlar»: one's own account, notifications and menu. Nothing here changes anything for anybody else. */
export function SettingsPage() {
  const { role } = useAuth()
  const { access } = useAccess()
  const { hash } = useLocation()
  // Our support inside a customer's company: the PIN is not theirs, and the notifications would be those of their own browser.
  const isVisiting = getImpersonation() !== null

  // «/admin/settings#bildirisler»: the notification center sends its reader to one card.
  useEffect(() => {
    if (hash) document.getElementById(hash.slice(1))?.scrollIntoView?.({ block: 'start' })
  }, [hash])

  return (
    <div className="set-page">
      <div className="set-column">
        <AccountCard role={role} access={access} isVisiting={isVisiting} />
        <ComfortCard />
        <CompanyCard role={role} access={access} />
      </div>
      {!isVisiting && (
        <div className="set-column">
          <NotificationsCard />
        </div>
      )}
    </div>
  )
}
