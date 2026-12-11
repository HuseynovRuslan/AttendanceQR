// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const auth = vi.hoisted(() => ({ token: null as string | null }))
vi.mock('../api/client', () => ({
  getToken: () => auth.token,
}))

import {
  COMPANY_FEATURE,
  companyFeatureOn,
  rememberCompanyFeatures,
  resetCompanyFeaturesForTests,
} from './companyFeatures'

function tokenFor(sub: string): string {
  const b64 = (o: object) => btoa(JSON.stringify(o)).replace(/=+$/, '').replace(/\+/g, '-').replace(/\//g, '_')
  return `${b64({ alg: 'HS256' })}.${b64({ sub, role: 'Employee' })}.sig`
}

beforeEach(() => {
  localStorage.clear()
  resetCompanyFeaturesForTests()
  auth.token = tokenFor('emp-1')
})
afterEach(() => {
  auth.token = null
})

describe('company opt-in features', () => {
  it('reads OFF for anything the server has not said is on (fail-closed)', () => {
    expect(companyFeatureOn(COMPANY_FEATURE.HourlyLeave)).toBe(false)
    expect(companyFeatureOn(COMPANY_FEATURE.SiteVisits)).toBe(false)
    expect(companyFeatureOn(COMPANY_FEATURE.ExitFaceCheck)).toBe(false)
  })

  it('turns on exactly the features the server listed, and off again when it stops listing them', () => {
    rememberCompanyFeatures(['hourly_leave'])
    expect(companyFeatureOn(COMPANY_FEATURE.HourlyLeave)).toBe(true)
    expect(companyFeatureOn(COMPANY_FEATURE.SiteVisits)).toBe(false)

    rememberCompanyFeatures([])
    expect(companyFeatureOn(COMPANY_FEATURE.HourlyLeave)).toBe(false)
  })

  it('keeps each person apart on a shared phone, and nobody signed in sees nothing', () => {
    rememberCompanyFeatures(['site_visits'])
    auth.token = tokenFor('emp-2')
    expect(companyFeatureOn(COMPANY_FEATURE.SiteVisits)).toBe(false)
    auth.token = tokenFor('emp-1')
    expect(companyFeatureOn(COMPANY_FEATURE.SiteVisits)).toBe(true)
    auth.token = null
    expect(companyFeatureOn(COMPANY_FEATURE.SiteVisits)).toBe(false)
  })

  it('survives a cold start with no signal — the last answer is read back from storage', () => {
    rememberCompanyFeatures(['exit_face_check'])
    resetCompanyFeaturesForTests() // a fresh page load: nothing in memory, only what was stored
    expect(companyFeatureOn(COMPANY_FEATURE.ExitFaceCheck)).toBe(true)
  })

  it('ignores junk in the answer and in storage', () => {
    rememberCompanyFeatures(['hourly_leave', 7, null, 'hourly_leave'] as unknown[])
    expect(companyFeatureOn(COMPANY_FEATURE.HourlyLeave)).toBe(true)

    localStorage.setItem('attendanceqr.companyFeatures', '{not json')
    resetCompanyFeaturesForTests()
    expect(companyFeatureOn(COMPANY_FEATURE.HourlyLeave)).toBe(false)
  })
})
