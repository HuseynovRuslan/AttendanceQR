import { Link } from 'react-router-dom'
import logo from './qrlog-on-dark.png'

/** The product's own wordmark at the top of the menu. Whose panel it is, the bar over the page says (CompanyMark). */
export function MenuLogo() {
  return (
    <Link to="/admin" className="sidebar-logo" title="Başlanğıc səhifə">
      <img className="menu-logo" src={logo} alt="QRLog" width={100} height={30} />
      <span className="logo-text"><span className="t2">Davamiyyət sistemi</span></span>
    </Link>
  )
}
