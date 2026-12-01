/**
 * The operator console's icons, exactly as the Figma design exports them («QRlog • Premium admin paneli»).
 *
 * Each one is the design's own SVG file, used where the design uses it — not a redraw. Their colours are
 * baked in per state, the way the design draws them; the sidebar's are used as CSS masks instead (see
 * `.opx-mask` in operator.css), because a menu item's icon has to follow the item's own colour as it
 * becomes active, and the design only drew the active state for one of them.
 */
import arrowAmber from './assets/arrow-amber.svg'
import arrowBlue from './assets/arrow-blue.svg'
import arrowWhite from './assets/arrow-white.svg'
import backLeft from './assets/back-left.svg'
import buildingBlue from './assets/building-blue.svg'
import buildingBlue22 from './assets/building-blue-22.svg'
import checkBlue from './assets/check-blue.svg'
import checkGreen from './assets/check-green.svg'
import checkGreen34 from './assets/check-green-34.svg'
import checkWhite14 from './assets/check-white-14.svg'
import chevronDown from './assets/chevron-down.svg'
import chevronDownBlue from './assets/chevron-down-blue.svg'
import chevronDownSm from './assets/chevron-down-sm.svg'
import chevronRight from './assets/chevron-right.svg'
import clockBlue from './assets/clock-blue.svg'
import dotActive from './assets/dot-active.svg'
import dotPassive from './assets/dot-passive.svg'
import dots from './assets/dots.svg'
import download from './assets/download.svg'
import downloadBlue from './assets/download-blue.svg'
import filter from './assets/filter.svg'
import helpBlue from './assets/help-blue.svg'
import kpiBuilding from './assets/kpi-building.svg'
import kpiBuildingDark from './assets/kpi-building-dark.svg'
import kpiClock from './assets/kpi-clock.svg'
import kpiGrid from './assets/kpi-grid.svg'
import kpiUsers from './assets/kpi-users.svg'
import kpiUsersDark from './assets/kpi-users-dark.svg'
import navBell from './assets/nav-bell.svg'
import navBuilding from './assets/nav-building.svg'
import navCard from './assets/nav-card.svg'
import navChart from './assets/nav-chart.svg'
import navCheck from './assets/nav-check.svg'
import navChevronDown from './assets/nav-chevron-down.svg'
import navChevronRight from './assets/nav-chevron-right.svg'
import navClock from './assets/nav-clock.svg'
import navGrid from './assets/nav-grid.svg'
import navHelp from './assets/nav-help.svg'
import navLogout from './assets/nav-logout.svg'
import navShield from './assets/nav-shield.svg'
import navUsers from './assets/nav-users.svg'
import pageLeft from './assets/page-left.svg'
import pageRight from './assets/page-right.svg'
import plusWhite from './assets/plus-white.svg'
import search26 from './assets/search-26.svg'
import shieldBlue from './assets/shield-blue.svg'
import shieldLight from './assets/shield-light.svg'
import sort from './assets/sort.svg'
import topBell from './assets/top-bell.svg'
import topBreadcrumbChevron from './assets/top-breadcrumb-chevron.svg'
import topSearch from './assets/top-search.svg'
import topShield from './assets/top-shield.svg'
import usersBlue from './assets/users-blue.svg'
import usersBlue22 from './assets/users-blue-22.svg'
import warningAmber from './assets/warning-amber.svg'
import warningOrange24 from './assets/warning-orange-24.svg'
import warningRed from './assets/warning-red.svg'
import warningRed22 from './assets/warning-red-22.svg'
import warningRed26 from './assets/warning-red-26.svg'

export const ICONS = {
  arrowAmber,
  arrowBlue,
  arrowWhite,
  backLeft,
  buildingBlue,
  buildingBlue22,
  checkBlue,
  checkGreen,
  checkGreen34,
  checkWhite14,
  chevronDown,
  chevronDownBlue,
  chevronDownSm,
  chevronRight,
  clockBlue,
  dotActive,
  dotPassive,
  dots,
  download,
  downloadBlue,
  filter,
  helpBlue,
  kpiBuilding,
  kpiBuildingDark,
  kpiClock,
  kpiGrid,
  kpiUsers,
  kpiUsersDark,
  navBell,
  navBuilding,
  navCard,
  navChart,
  navCheck,
  navChevronDown,
  navChevronRight,
  navClock,
  navGrid,
  navHelp,
  navLogout,
  navShield,
  navUsers,
  pageLeft,
  pageRight,
  plusWhite,
  search26,
  shieldBlue,
  shieldLight,
  sort,
  topBell,
  topBreadcrumbChevron,
  topSearch,
  topShield,
  usersBlue,
  usersBlue22,
  warningAmber,
  warningOrange24,
  warningRed,
  warningRed22,
  warningRed26,
} as const

export type IconName = keyof typeof ICONS
