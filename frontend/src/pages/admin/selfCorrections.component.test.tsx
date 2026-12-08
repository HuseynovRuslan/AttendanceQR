// @vitest-environment jsdom
import { cleanup, render, screen, within } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { CORRECTION_ERROR, DECISION_ERROR, MAX_SPAN_HOURS, UNDO_ERROR, correctionError } from '../../components/CorrectionReason'
import { SelfCorrectionsPage } from './SelfCorrectionsPage'

/**
 * «Öz düzəlişləri» (the single-admin rule of 2026-10-16): every correction somebody made to their own day, in
 * the open — and, where the company asks for a second approval, the buttons only for whoever may answer it.
 */

const net = vi.hoisted(() => ({ role: 'Admin' as 'Admin' | 'Employee', list: null as unknown }))

vi.mock('../../auth/AuthContext', () => ({
  useAuth: () => ({
    token: 't', isAuthenticated: true, role: net.role, employeeId: 'me', email: 'sinaq@test.local',
    mustChangePin: false, saveToken: () => {}, logout: () => {}, profiles: [], switchProfile: () => {},
  }),
}))
vi.mock('../../api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../api/client')>()),
  apiRequest: vi.fn(async (path: string) =>
    path.startsWith('/api/admin/attendance/self-corrections') ? { status: 200, data: net.list } : { status: 404, data: null }),
}))

afterEach(() => cleanup())

const item = (over: Record<string, unknown> = {}) => ({
  id: 'c1', employeeId: 'a1', employeeName: 'Tək Admin', date: '2026-09-14', kind: 'Update',
  checkInBeforeUtc: '2026-09-14T05:00:00Z', checkOutBeforeUtc: '2026-09-14T14:00:00Z',
  checkInAfterUtc: '2026-09-14T05:00:00Z', checkOutAfterUtc: '2026-09-14T15:30:00Z',
  reason: 'Gec çıxdım, telefon oturmuşdu', atUtc: '2026-09-15T06:00:00Z',
  awaitsApproval: false, decision: null, mayDecide: false, ...over,
})

function renderPage() {
  return render(<MemoryRouter><SelfCorrectionsPage /></MemoryRouter>)
}

describe('«Öz düzəlişləri»', () => {
  it('shows a correction with its reason and the times before and after', async () => {
    net.role = 'Admin'
    net.list = { needsApproval: false, approverAvailable: false, items: [item()] }
    renderPage()
    const row = (await screen.findByText('Gec çıxdım, telefon oturmuşdu')).closest('tr')!
    expect(within(row).getByText('Vaxt düzəlişi')).toBeTruthy()
    expect(within(row).getByText('Tətbiq olunub')).toBeTruthy()
    expect(within(row).getByText(/→/)).toBeTruthy()
    expect(within(row).queryByText('Təsdiqlə')).toBeNull()
  })

  it('offers the approval only to whoever may give it', async () => {
    net.role = 'Employee'
    net.list = { needsApproval: true, approverAvailable: false, items: [item({ awaitsApproval: true, mayDecide: true })] }
    renderPage()
    const row = (await screen.findByText('Təsdiq gözləyir')).closest('tr')!
    expect(within(row).getByText('Təsdiqlə')).toBeTruthy()
    expect(within(row).getByText('Rədd et')).toBeTruthy()
    // Not the company's setting to change for an approver who is not the administrator.
    expect(screen.queryByText('Öz düzəlişi ikinci təsdiq istəsin')).toBeNull()
  })

  it('will not switch the second approval on while nobody could give it', async () => {
    net.role = 'Admin'
    net.list = { needsApproval: false, approverAvailable: false, items: [] }
    renderPage()
    const box = (await screen.findByText('Öz düzəlişi ikinci təsdiq istəsin')).closest('label')!.querySelector('input')!
    expect(box.disabled).toBe(true)
    expect(screen.getByText(/Hələ təsdiq verə biləcək şəxs yoxdur/)).toBeTruthy()
  })
})

describe('a refused correction of one’s own day says who can make it', () => {
  it('names them', () => {
    expect(correctionError({ error: 'OwnAttendance', correctors: ['Aynur Həsənova'] }, 'x'))
      .toBe('Öz gününüzü düzəldə bilməzsiniz — bu günü Aynur Həsənova düzəldə bilər.')
  })
  it('falls back to the plain refusal and to the screen’s own words', () => {
    expect(correctionError({ error: 'OwnAttendance' }, 'x')).toContain('Öz davamiyyətinizə düzəliş edə bilməzsiniz')
    expect(correctionError({ error: 'Something' }, 'Alınmadı')).toBe('Alınmadı')
  })
})

describe('DAT-001: an impossible day is named, and on a decision screen the way out is the request', () => {
  const codes = ['SpanTooLong', 'CheckInOutsideDay', 'OverlapsAnotherRecord', 'DayTooLong']

  it('has words for every refusal on both kinds of screen, with the server’s limit', () => {
    for (const code of codes) {
      expect(CORRECTION_ERROR[code]).toBeTruthy()
      expect(DECISION_ERROR[code]).toBeTruthy()
    }
    expect(MAX_SPAN_HOURS).toBe(28) // ManualTimeRules.MaxSpanHours
    expect(correctionError({ error: 'SpanTooLong' }, 'x')).toContain('28 saatdan uzun')
    expect(correctionError({ error: 'DayTooLong' }, 'x')).toContain('sahə ziyarətləri')
  })

  it('tells the decider to reject the request, not to edit times there is no box for', () => {
    for (const code of codes) expect(correctionError({ error: code }, 'x', DECISION_ERROR)).toMatch(/rədd edin/)
    // Everything else reads as on the edit screens.
    expect(correctionError({ error: 'RecordChanged' }, 'x', DECISION_ERROR)).toBe(CORRECTION_ERROR.RecordChanged)
  })

  it('tells whoever undoes a check-out to type the real one instead — the only two refusals an undo can get', () => {
    const undo = { ...CORRECTION_ERROR, ...UNDO_ERROR }
    expect(Object.keys(UNDO_ERROR).sort()).toEqual(['CheckInOutsideDay', 'OverlapsAnotherRecord'])
    for (const code of Object.keys(UNDO_ERROR))
      expect(correctionError({ error: code }, 'x', undo)).toContain('real çıxış vaxtını yazın')
    // The rest of an undo's refusals read as everywhere else.
    expect(correctionError({ error: 'AnotherBlockOpen' }, 'x', undo)).toBe(CORRECTION_ERROR.AnotherBlockOpen)
    // An open day typed onto the evening before is told where it belongs.
    expect(CORRECTION_ERROR.CheckInOutsideDay).toContain('girişin olduğu günə yazın')
  })

  it('tells whoever types a stretch beside a day left open to type that day’s real check-out first', () => {
    // The server refuses it (ManualTimeGuard): the day's next scan could close the open day over the stretch.
    expect(CORRECTION_ERROR.OverlapsAnotherRecord).toContain('çıxışı yazılmamış (açıq) qeyd')
    expect(CORRECTION_ERROR.OverlapsAnotherRecord).toContain('real çıxış vaxtını yazın')
    expect(DECISION_ERROR.OverlapsAnotherRecord).toContain('çıxışı yazılmamış (açıq) qeyd')
    expect(DECISION_ERROR.OverlapsAnotherRecord).toMatch(/rədd edin/)
  })

  it('says a change that waited too long for the person’s other write changed nothing and may be sent again', () => {
    // The server's 409 «PersonBusy» (ManualTimeGuard.LockPersonAsync): nothing was written, on every correcting screen.
    for (const map of [CORRECTION_ERROR, DECISION_ERROR]) {
      expect(correctionError({ error: 'PersonBusy' }, 'fallback', map)).toContain('heç nə dəyişmədi')
      expect(correctionError({ error: 'PersonBusy' }, 'fallback', map)).toContain('yenidən cəhd edin')
    }
  })
})
