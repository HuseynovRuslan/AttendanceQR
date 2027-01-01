import { useBranding } from '../../../branding/BrandingContext'
import { BrandLogo } from '../../../components/BrandLogo'

/** The LogoKey of a company that shows the product's own logo (see components/BrandLogo). It is already in the menu. */
const PRODUCT_LOGO = '/brand/qrlog.svg'

/** The company's own logo, or its first letter, in the bar over the page. */
export function CompanyMark() {
  const { logoUrl, color } = useBranding()
  const isProduct = logoUrl ? logoUrl === PRODUCT_LOGO : !color
  if (isProduct) return null
  return <span className="company-mark"><BrandLogo size={34} /></span>
}
