import type { ComponentType, SVGProps } from 'react'
import { Link } from 'react-router-dom'
import type { MyAccess } from '../../../api/me'
import { IconBuilding, IconCalendar, IconChevronRight, IconMoney, IconShield } from '../../../components/icons'
import type { Role } from '../../../lib/jwt'
import { canOpen } from '../../../lib/panelAccess'

interface Shortcut {
  path: string
  title: string
  hint: string
  Icon: ComponentType<SVGProps<SVGSVGElement>>
}

const SHORTCUTS: Shortcut[] = [
  { path: 'locations', title: 'Filiallar', hint: 'Ünvan, xəritədə radius, iş saatı və QR kod', Icon: IconBuilding },
  { path: 'non-working-days', title: 'Qeyri-iş günləri', hint: 'Bayramlar və şirkətin istirahət günləri', Icon: IconCalendar },
  { path: 'access', title: 'Səlahiyyətlər', hint: 'Kimin hansı rolu, harada var', Icon: IconShield },
  { path: 'billing', title: 'Abunəlik', hint: 'Paket, aylıq məbləğ və ödənişlər', Icon: IconMoney },
]

/** The way to what belongs to the whole company. The same rows stay in the menu, under «Tənzimləmələr». */
export function CompanyCard({ role, access }: { role: Role | null; access: MyAccess | null }) {
  const shown = SHORTCUTS.filter(({ path }) => canOpen(path, role, access))
  if (shown.length === 0) return null
  return (
    <section className="card card-pad" aria-labelledby="set-company">
      <h2 className="card-title" id="set-company">Şirkət</h2>
      {shown.map(({ path, title, hint, Icon }) => (
        <Link key={path} className="set-row set-link" to={`/admin/${path}`}>
          <Icon />
          <span className="set-text">
            <span className="set-title">{title}</span>
            <span className="set-hint">{hint}</span>
          </span>
          <IconChevronRight />
        </Link>
      ))}
    </section>
  )
}
