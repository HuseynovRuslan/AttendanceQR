// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { DayAttendanceRow } from '../../api/admin'
import { TodayRow, type TodayRowProps } from './TodayRow'

/**
 * «Çıxış selfisi» on the today board: the exit's verdict sits beside the exit time — a missing selfie with its reason,
 * never a tick — and the exit photograph's button is drawn for any selfie in storage (a match too, and one still waiting
 * for its check, since 08.12.2026), for somebody who may see photos, while the company has the module on.
 */
vi.mock('../../components/EmployeeLink', () => ({ EmployeeLink: ({ name }: { name: string }) => <span>{name}</span> }))

afterEach(cleanup)

const base: DayAttendanceRow = {
  employeeId: 'e1', employeeName: 'Çıxan İşçi', locationId: 'l1', locationName: 'Filial', status: 'OnTime',
  checkInAtUtc: '2026-12-07T05:00:00Z', checkOutAtUtc: '2026-12-07T14:00:00Z', recordId: 'r1', hasPhoto: true,
  faceMatchStatus: 'Ok', faceMatchScore: 98,
} as DayAttendanceRow

function row(over: Partial<DayAttendanceRow>, props: Partial<TodayRowProps> = {}) {
  const onExitPhoto = vi.fn()
  render(
    <table><tbody>
      <TodayRow
        r={{ ...base, ...over }}
        showLocCol={false} showPosition={false} showSchedule={false} showWorked={false} isToday
        workedText="" running={false} mayViewPhotos mayGiveReason={false} assigning={false} photoBusy={false}
        exitModuleOn onPosition={() => {}} onLocation={() => {}} onReason={() => {}} onPhoto={() => {}}
        onExitPhoto={onExitPhoto}
        {...props}
      />
    </tbody></table>,
  )
  return onExitPhoto
}

describe('the exit face check on the board', () => {
  it('a mismatch reads in words beside the exit, and its photograph opens', () => {
    const open = row({ checkOutFaceMatchStatus: 'Mismatch', checkOutFaceMatchScore: 31, hasCheckOutPhoto: true })

    expect(screen.getByText('Uyğunsuz 31%')).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'Çıxış şəklini gör' }))
    expect(open).toHaveBeenCalledTimes(1)
  })

  it('a missing selfie says so, with its reason — never a tick, and no photograph to open', () => {
    row({ checkOutFaceMatchStatus: 'NotChecked', checkOutPhotoMissing: 'timeout', hasCheckOutPhoto: false })

    const tag = screen.getByText('Şəkil yoxdur').closest('.tag')!
    expect(tag.getAttribute('title')).toBe('Çıxış şəkli yoxdur: kamera vaxtında açılmadı')
    expect(screen.queryByRole('button', { name: 'Çıxış şəklini gör' })).toBeNull()
  })

  it('a match is a quiet tick, and its photograph opens like any other (owner, 08.12.2026)', () => {
    const open = row({ checkOutFaceMatchStatus: 'Ok', checkOutFaceMatchScore: 95, hasCheckOutPhoto: true })

    expect(screen.getByText('✓ 95%')).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'Çıxış şəklini gör' }))
    expect(open).toHaveBeenCalledTimes(1)
  })

  it('a stored selfie still waiting for its check opens — with no face service it would wait for good', () => {
    const open = row({ checkOutFaceMatchStatus: 'NotChecked', hasCheckOutPhoto: true })

    expect(screen.getByText('Yoxlanılır')).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'Çıxış şəklini gör' }))
    expect(open).toHaveBeenCalledTimes(1)
  })

  it('a selfie still in the upload queue, or one that never reached storage, offers no photograph', () => {
    row({ checkOutFaceMatchStatus: 'NotChecked', hasCheckOutPhoto: false })
    expect(screen.getByText('Yoxlanılır')).toBeTruthy()
    expect(screen.queryByRole('button', { name: 'Çıxış şəklini gör' })).toBeNull()
    cleanup()

    row({ checkOutFaceMatchStatus: 'Ok', checkOutFaceMatchScore: 95, hasCheckOutPhoto: false })
    expect(screen.queryByRole('button', { name: 'Çıxış şəklini gör' })).toBeNull()
  })

  it('no photograph button for somebody who may not see photos, nor with the module off', () => {
    row({ checkOutFaceMatchStatus: 'NoFace', hasCheckOutPhoto: true }, { mayViewPhotos: false })
    expect(screen.getByText('Üz yoxdur')).toBeTruthy()
    expect(screen.queryByRole('button', { name: 'Çıxış şəklini gör' })).toBeNull()
    cleanup()

    row({ checkOutFaceMatchStatus: 'NoFace', hasCheckOutPhoto: true }, { exitModuleOn: false })
    expect(screen.getByText('Üz yoxdur')).toBeTruthy()
    expect(screen.queryByRole('button', { name: 'Çıxış şəklini gör' })).toBeNull()
  })

  it('a company without the module, or an exempt person: the row is exactly as before', () => {
    row({ checkOutFaceMatchStatus: null })

    expect(screen.queryByText(/Şəkil yoxdur|Yoxlanılır|Uyğunsuz/)).toBeNull()
    expect(screen.queryByRole('button', { name: 'Çıxış şəklini gör' })).toBeNull()
    // The arrival's own camera button is still there, untouched.
    expect(screen.getByRole('button', { name: 'Giriş şəklini gör' })).toBeTruthy()
  })
})
