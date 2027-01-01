import type { Dict } from '../translate'
import { access } from './access'
import { announcements } from './announcements'
import { approvals } from './approvals'
import { attendance } from './attendance'
import { checks } from './checks'
import { common } from './common'
import { dailyReport } from './dailyReport'
import { dashboard } from './dashboard'
import { devices } from './devices'
import { employees } from './employees'
import { equipment } from './equipment'
import { fieldVisits } from './fieldVisits'
import { help } from './help'
import { leaves } from './leaves'
import { locations } from './locations'
import { menu } from './menu'
import { registers } from './registers'
import { reports } from './reports'
import { schedules } from './schedules'
import { settings } from './settings'
import { today } from './today'

/**
 * Every Russian and English text of the panel: Azerbaijani text → [Russian, English], one file per part of the menu.
 * Only somebody who chose one of the two languages downloads it.
 */
export const dictionary: Dict = {
  ...access,
  ...announcements,
  ...approvals,
  ...attendance,
  ...checks,
  ...common,
  ...dailyReport,
  ...dashboard,
  ...devices,
  ...employees,
  ...equipment,
  ...fieldVisits,
  ...help,
  ...leaves,
  ...locations,
  ...menu,
  ...registers,
  ...reports,
  ...schedules,
  ...settings,
  ...today,
}
