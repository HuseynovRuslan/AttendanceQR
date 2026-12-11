import { describe, expect, it } from 'vitest'
import { dateLabel, durationLabel, errorText, formProblem, minutesBetween, unpaidPayNote } from './hourlyLeave'

describe('hourly leave helpers', () => {
  it('measures an interval, crossing midnight when the end is not after the start', () => {
    expect(minutesBetween('12:00', '14:30')).toBe(150)
    expect(minutesBetween('23:00', '01:00')).toBe(120)
    expect(minutesBetween('12:00', '12:00')).toBeNull()
    expect(minutesBetween('25:00', '12:00')).toBeNull()
    expect(minutesBetween('', '12:00')).toBeNull()
  })

  it('reads a duration the way people say it', () => {
    expect(durationLabel(45)).toBe('45 dəq')
    expect(durationLabel(120)).toBe('2 saat')
    expect(durationLabel(150)).toBe('2 saat 30 dəq')
  })

  it('says what is wrong with the form before it is sent', () => {
    expect(formProblem('12:00', '12:10', 'Həkim')).toContain('15 dəqiqə')
    expect(formProblem('08:00', '21:00', 'Həkim')).toContain('12 saatdan')
    expect(formProblem('12:00', '13:00', ' ')).toBe('Səbəbi yazın.')
    expect(formProblem('12:00', '13:00', 'Həkim')).toBeNull()
  })

  it('turns a server refusal into a sentence and keeps a fallback for the unknown', () => {
    expect(errorText('Overlaps')).toBe('Bu saatlarda artıq başqa icazə var.')
    expect(errorText('CoversWholeShift')).toContain('məzuniyyət')
    // A support session is refused by the server; the screen says why instead of «Alınmadı».
    expect(errorText('NotDuringImpersonation')).toContain('Dəstək sessiyasında')
    expect(errorText('Nonsense')).toBe('Alınmadı. Yenidən cəhd edin.')
    expect(errorText(undefined, 'X')).toBe('X')
    expect(dateLabel('2026-12-14')).toBe('14.12.2026')
  })

  it('says an unpaid leave costs at most its length, and never the hours worked inside it', () => {
    // Payroll's rule (AttendanceCalculator.ApplyHourlyLeave): only the leave time not spent at work is deducted.
    const note = unpaidPayNote(90)
    expect(note).toContain('işləmədiyi saatlar maaşdan çıxılır')
    expect(note).toContain('ən çoxu 1 saat 30 dəq')
    expect(note).toContain('günün öz iş saatına nisbətdə')
    expect(note).toContain('işlədiyi saatlar silinmir və çıxılmır')
    expect(unpaidPayNote(null)).not.toContain('ən çoxu')
    expect(unpaidPayNote(null)).toContain('işlədiyi saatlar silinmir')
  })
})
