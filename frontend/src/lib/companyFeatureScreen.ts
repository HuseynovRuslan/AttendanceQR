import { useEffect, useState } from 'react'
import { getMyProfile } from '../api/attendance'
import { useCompanyFeature, type CompanyFeature } from './companyFeatures'

/** What a module's own screen may show: the module, the «not active» line, or neither yet. */
export type CompanyFeatureScreen = 'on' | 'off' | 'asking'

/**
 * Whether an opt-in module's OWN screen (Ziyarətlər, Saatlıq icazə) may open — asked of the server once when the phone
 * does not know.
 *
 * The remembered switches (lib/companyFeatures) are filled by the profile and the panel's access, so a screen opened
 * before either had been read in this session — a link from a notification, a bookmark, the app reopened on that page,
 * its data cleared — found nothing, took unknown for off, and told the employee the module was not active while it was
 * (seen at 360 px, 2026-12-07). Here the screen reads the profile once (which refreshes the switches) and shows neither
 * the module nor the «not active» line until that answer is in. With no line the request fails and what the phone last
 * knew stands — and the server still refuses a switched-off module on every request, whatever this says.
 */
export function useCompanyFeatureScreen(key: CompanyFeature): CompanyFeatureScreen {
  const on = useCompanyFeature(key)
  const [asked, setAsked] = useState(false)

  useEffect(() => {
    if (on || asked) return
    let live = true
    getMyProfile()
      .catch(() => undefined)
      .finally(() => {
        if (live) setAsked(true)
      })
    return () => {
      live = false
    }
  }, [on, asked])

  return on ? 'on' : asked ? 'off' : 'asking'
}
