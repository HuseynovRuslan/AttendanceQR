import { memo, type MouseEvent } from 'react'
import type { DayAttendanceRow } from '../../api/admin'
import { EmployeeLink } from '../../components/EmployeeLink'
import { StatusBadge, dayVisual } from '../../components/StatusBadge'
import { FaceFlagBadge } from '../../components/FaceFlagBadge'
import { ExitCheckTag } from '../../components/ExitCheckTag'
import { IconCamera, IconClock, IconPencil } from '../../components/icons'
import { exitCheckView } from '../../lib/exitSelfie'
import { fmtTime } from '../../lib/format'
import { dayOffline, offlineBlocks, offlineTitle } from '../../lib/offlineFlags'
import { POOR_ACCURACY_METERS } from '../../lib/geo'
import { initials, shiftHours, shiftTitle } from './todayShift'
import { boardExitOf } from './exportRows'

/**
 * One line of the board — pulled out of the page and memoised.
 *
 * Why it is its own component: Bakı Abadlıq puts 488 people on this table and nothing virtualises it,
 * so every re-render of the page was a re-render of 488 rows. Pressing a status card («İşdə») changes
 * nothing about the people who stay on screen, yet React re-rendered all of them and the board froze
 * for a moment on every press — reported from the field the day the redesign shipped.
 *
 * Memoisation only pays if the props are stable, which is what shapes this interface: every handler
 * is a `useCallback` with no dependencies, the derived strings (worked time, the day's hours) arrive
 * ready-made rather than as a clock the row reads for itself, and the reason MENU is not here at all
 * — it is `position: fixed`, so it is rendered once at page level instead of being a conditional
 * branch inside 488 rows.
 *
 * The one case this cannot help is the thirty-second poll: it replaces every row object, so every row
 * is genuinely new. That is the right trade — a background refresh may cost what a button press
 * must not.
 */
export interface TodayRowProps {
  r: DayAttendanceRow
  showLocCol: boolean
  showPosition: boolean
  showSchedule: boolean
  showWorked: boolean
  /** «Incomplete» reads «İşdə» today and «Çıxış yoxdur» on a past date. */
  isToday: boolean
  /** Already formatted («08:53»), empty when there is nothing to count. */
  workedText: string
  /** Still at work — the figure is counting up, so it takes the company's accent. */
  running: boolean
  mayViewPhotos: boolean
  /** May file a reason (a leave) from the board — false for a role without «leaves.manage». */
  mayGiveReason: boolean
  assigning: boolean
  photoBusy: boolean
  /** «Çıxış selfisi»: the company has the exit face check on now (its exit photographs may be opened). */
  exitModuleOn?: boolean
  exitPhotoBusy?: boolean
  onPosition: (position: string) => void
  onLocation: (locationId: string) => void
  onReason: (e: MouseEvent, employeeId: string) => void
  onPhoto: (r: DayAttendanceRow) => void
  onExitPhoto?: (r: DayAttendanceRow) => void
}

/**
 * How sure the phone was of where it stood, shown only when it matters (audit 03.12.2026, P1-3 and P1-6; the owner's
 * answer of 04.12.2026: «qeyd et, admin görsün»). Neither refused the scan — a coarse fix inside the fence is taken at
 * once (owner's decision, 03.12.2026), and a mock-location app is flagged like a face that did not match. The number
 * is on the tag so the admin can weigh it: ±150 m at a park is one thing, ±900 m is another.
 */
function PlaceTags({ accuracy, mock }: { accuracy?: number | null; mock?: boolean | null }) {
  return (
    <>
      {mock === true && (
        <span
          className="tag"
          title="Android tətbiqi telefonda saxta məkan proqramı tapıb — göstərilən yer saxta ola bilər. Skan bloklanmayıb: selfiyə və vaxta baxın."
          style={{ marginLeft: 6, background: 'var(--clay-bg, #FDECEA)', color: 'var(--clay, #B91C1C)' }}
        >
          ⚠ saxta GPS
        </span>
      )}
      {accuracy != null && accuracy > POOR_ACCURACY_METERS && (
        <span
          className="tag"
          title={`Telefonun GPS-i kobud idi (±${accuracy} m): işçi filialdan bu qədər aralıda ola bilərdi. Skan bloklanmayıb.`}
          style={{ marginLeft: 6, background: 'var(--amber-bg)', color: 'var(--amber)' }}
        >
          📡 kobud GPS ±{accuracy} m
        </span>
      )}
    </>
  )
}

const PAST_INCOMPLETE = { cls: 'b-absent', label: 'Çıxış yoxdur', icon: 'x' as const }
/** «Elastik qrafik», no scan: nothing was due, nothing was missed — not a day off and not an absence. */
const FLEXIBLE_NO_SCAN = { cls: 'b-pending', label: 'Giriş yoxdur', icon: 'calendar' as const }

function Row({
  r, showLocCol, showPosition, showSchedule, showWorked, isToday,
  workedText, running, mayViewPhotos, mayGiveReason, assigning, photoBusy,
  exitModuleOn = false, exitPhotoBusy = false,
  onPosition, onLocation, onReason, onPhoto, onExitPhoto,
}: TodayRowProps) {
  const hours = showSchedule ? (r.isFlexible ? 'Sərbəst' : shiftHours(r)) : null
  // «Çıxış selfisi»: its photograph opens on every check-out with a stored selfie and a verdict (owner, 08.12.2026), for
  // whoever may open the arrival's — the server enforces the same right and scope.
  const exitOpens = mayViewPhotos && !!r.recordId && !!onExitPhoto
    && !!exitCheckView(r.checkOutFaceMatchStatus, r.checkOutFaceMatchScore, r.checkOutPhotoMissing, !!r.hasCheckOutPhoto, exitModuleOn)?.canOpen
  const canGiveReason = mayGiveReason && (r.status === 'Absent' || r.status === 'Onboarding' || r.status === 'DayOff'
    || ((r.status === 'OnLeave' || r.status === 'Permission') && !!r.leaveId))
  const offline = dayOffline(r)

  return (
    <tr>
      <td data-label="İşçi">
        <span className="att-emp">
          {/* Initials, not a thumbnail: the selfie is the audit control and opens on demand, and a
              column of faces would be two hundred signed URLs on a screen that is read in a room with
              other people in it. */}
          <span className="att-av" aria-hidden="true">{initials(r.employeeName)}</span>
          <span className="att-emp-t">
            <span className="att-emp-n"><EmployeeLink id={r.employeeId} name={r.employeeName} /></span>
            {/* The job title sits under the name, where the design puts it — and stays the filter it
                was: one click narrows the board to that trade. */}
            {r.position && !showPosition && (
              <button
                className="att-emp-p"
                onClick={() => onPosition(r.position!)}
                title={`Yalnız «${r.position}» vəzifəsi`}
              >
                {r.position}
              </button>
            )}
          </span>
        </span>
      </td>
      {showLocCol && (
        <td data-label="Ərazi">
          <button className="tbl-filter" onClick={() => onLocation(r.locationId)}>
            {r.locationName}
          </button>
        </td>
      )}
      {showPosition && (
        <td data-label="Vəzifə">
          {r.position
            ? <button className="tbl-filter" onClick={() => onPosition(r.position!)}>{r.position}</button>
            : null}
        </td>
      )}
      {showSchedule && (
        <td data-label="İş qrafiki">
          {hours
            ? (
              <span className="att-sched" title={shiftTitle(r)}>
                <IconClock />
                {hours}
              </span>
            )
            : <span className="att-none">—</span>}
        </td>
      )}
      <td data-label="Status">
        {/* Pencil next to the badge on a Qayıb row (to pin a reason) or an assigned single-day leave
            (to change it, or revert to Qayıb). The menu it opens lives at page level. */}
        <span style={{ display: 'inline-flex', alignItems: 'center', gap: 2 }}>
          <StatusBadge
            status={r.status}
            override={r.status === 'Incomplete' && !isToday ? PAST_INCOMPLETE
              : r.isFlexible && r.status === 'DayOff' && !r.leaveType ? FLEXIBLE_NO_SCAN
              : dayVisual(r.status, r.leaveType)}
          />
          {/* Which rows can be given a reason.
              «Aktivləşdirməyib»: the person whose day nobody can decide but a human — no scan history,
              so the system will never call them absent by itself.
              «İstirahət»: a rest day is the branch's calendar, not a statement about the person, and
              somebody on that day may in fact be on holiday or off sick. The Fəvvarələr manager had
              nineteen people reading «İstirahət» on a Sunday, some of them on leave and some ill, and
              no way to say so from this screen — the pencil simply never appeared on those rows. */}
          {canGiveReason && (
            assigning ? (
              <span className="muted" style={{ marginLeft: 6, fontSize: 12 }}>…</span>
            ) : (
              <button
                className="reason-pencil"
                title="Səbəb təyin et / dəyiş"
                onClick={(e) => onReason(e, r.employeeId)}
              >
                <IconPencil />
              </button>
            )
          )}
        </span>
        {/* Who pinned this reason. It was a second line under the badge, which made every leave row
            twice the height of the ones around it — on a board of two hundred names, uneven rows are
            what stops the eye tracking down a column. */}
        {r.leaveAssignedBy && <span className="tbl-by" title={`Təyin edən: ${r.leaveAssignedBy}`}>ⓘ</span>}
        {/* A Qayıb somebody wrote by hand says whose decision it was — it costs a day's pay. */}
        {r.absenceMarkedBy && <span className="tbl-by" title={`Qayıbı yazan: ${r.absenceMarkedBy}`}>✋</span>}
        {/* This giriş-çıxış was entered/changed by hand, not scanned — attribute it. */}
        {r.manualBy && (
          <div style={{ fontSize: 11, marginTop: 4, color: 'var(--amber)' }}>
            Əl ilə daxil edilib · {r.manualBy}
          </div>
        )}
        {/* Not a manual entry and not a poster scan: the worker closed their own field visit and went
            home, which closed this day at the moment they left the site. */}
        {r.closedByFieldVisit && (
          <div style={{ fontSize: 11, marginTop: 4, color: 'var(--c600)' }}>
            📍 Ərazi çıxışı ilə bağlandı
          </div>
        )}
      </td>
      <td className="mono" data-label="Giriş">
        {(r.checkInAtUtc ?? r.fieldCheckInAtUtc) ? fmtTime(r.checkInAtUtc ?? r.fieldCheckInAtUtc) : ''}
        {r.status === 'Field' && (
          <span
            className="tag"
            title="Sahə ziyarəti — GPS ilə"
            style={{ marginLeft: 6, background: 'var(--leaf-bg)', color: 'var(--leaf-d)' }}
          >
            📍 sahə
          </span>
        )}
        {offline.offline && (
          // SEC-003: the tooltip puts the phone's time beside the server's for each offline side. A time the server
          // doubts and nobody has checked reads «şübhəli» — it is on «Problemlər» to be checked or voided. On a day
          // of several stretches this is ANY stretch: the row's own fields are only the first one's.
          <span
            className="tag"
            title={offlineTitle(r)}
            style={{
              marginLeft: 6,
              background: offline.doubt ? 'var(--clay-bg, #fde2d6)' : 'var(--amber-bg)',
              color: offline.doubt ? 'var(--clay)' : 'var(--amber)',
            }}
          >
            {offline.doubt ? '⚠️ şübhəli oflayn' : '📴 oflayn'}
          </span>
        )}
        <PlaceTags accuracy={r.checkInAccuracyMeters} mock={r.checkInMockLocation} />
        {r.selfCorrected && (
          <span
            className="tag"
            title="Bu günü işçi özü düzəldib — şirkətdə başqa düzəliş edən yox idi. Səbəb və əvvəlki vaxtlar «Öz düzəlişləri»ndədir."
            style={{ marginLeft: 6, background: 'var(--clay-bg, #FDECEA)', color: 'var(--clay, #B91C1C)' }}
          >
            öz düzəlişi
          </span>
        )}
        {r.lateArrivalReason && (
          <div style={{ fontSize: 11, color: 'var(--amber)', fontWeight: 600, marginTop: 2 }}>
            Gec: {r.lateArrivalReason}
          </div>
        )}
      </td>
      <td className="mono" data-label="Çıxış">
        {/* On a day worked in two stretches this is the NIGHT's departure, not the morning block's —
            otherwise the row would read «07:00 → 11:00» and look as though the nine hours after ten at
            night were never recorded. */}
        {/* The LAST session's departure, and nothing while it is open — falling back to the first session's
            exit showed somebody back at work as gone. The day's Excel reads the same function. */}
        {boardExitOf(r) ? fmtTime(boardExitOf(r)) : ''}
        {r.checkOutAtUtc && <PlaceTags accuracy={r.checkOutAccuracyMeters} mock={r.checkOutMockLocation} />}
        {/* «Çıxış selfisi»: the exit's own face check — a missing selfie with its reason, never a tick. */}
        {r.checkOutAtUtc && (
          <ExitCheckTag
            status={r.checkOutFaceMatchStatus}
            score={r.checkOutFaceMatchScore}
            missing={r.checkOutPhotoMissing}
            hasPhoto={!!r.hasCheckOutPhoto}
            moduleOn={exitModuleOn}
          />
        )}
        {exitOpens && (
          <button
            className="tbl-icon"
            style={{ marginLeft: 4 }}
            disabled={exitPhotoBusy}
            onClick={() => onExitPhoto!(r)}
            title="Çıxış şəklini gör"
            aria-label="Çıxış şəklini gör"
          >
            {exitPhotoBusy ? '…' : <IconCamera />}
          </button>
        )}
        {/* The count alone did not read: «07:18 → 11:19 · 2 blok» looked like one unbroken stretch
            with a puzzling label, and the whole point of a split day is that the person went home in
            between. So the stretches are named under the times. */}
        {(r.blocks ?? 1) > 1 && r.blockSpans && (
          <div style={{ fontSize: 11, color: 'var(--c400)', marginTop: 3, lineHeight: 1.5 }}>
            {r.blockSpans.map((b, i) => (
              <div key={i}>
                {i + 1}. {b.inAtUtc ? fmtTime(b.inAtUtc) : '—'} → {b.outAtUtc ? fmtTime(b.outAtUtc) : 'işdə'}
                {/* Which stretch the badge above is about — a doubtful evening block behind an ordinary morning. */}
                {offlineBlocks(r) && b.wasOffline && (
                  <span
                    title={b.offlineNeedsReview ? 'Şübhəli oflayn — «Problemlər»də yoxlanılmalıdır' : 'Oflayn qeydə alınıb'}
                    style={{ marginLeft: 4, color: b.offlineNeedsReview ? 'var(--clay)' : 'var(--amber)', fontWeight: 700 }}
                  >
                    {b.offlineNeedsReview ? '⚠️ şübhəli' : '📴'}
                  </span>
                )}
              </div>
            ))}
          </div>
        )}
        {r.earlyDepartureReason && <div className="tbl-note">Tez: {r.earlyDepartureReason}</div>}
      </td>
      {showWorked && (
        <td className="mono" data-label="İş vaxtı">
          {workedText
            ? (
              <span
                className={`att-worked${running ? ' live' : ''}`}
                title={running ? 'İşdədir — indiyə qədər' : undefined}
              >
                {workedText}
              </span>
            )
            : <span className="att-none">—</span>}
        </td>
      )}
      <td data-label="Əməliyyat">
        <span className="att-act">
          <FaceFlagBadge status={r.faceMatchStatus} score={r.faceMatchScore} compact />
          {/* Şəkli olan HƏR sətirdə (sahibin qərarı, 2026-08-31). Əvvəl yalnız üz-uyğunsuzluğu flaqlı
              və ortaq telefonlu sətirlərdə göstərilirdi; səbəb R2-dən yüklənmə gecikməsi idi, o isə
              burada tətbiq olunmur — şəkil YALNIZ düyməyə basanda çəkilir. Menecerdə görünmür:
              `mayViewPhotos`. */}
          {mayViewPhotos && r.hasPhoto && r.recordId ? (
            <button
              className="tbl-icon"
              disabled={photoBusy}
              onClick={() => onPhoto(r)}
              title="Giriş şəklini gör"
              aria-label="Giriş şəklini gör"
            >
              {photoBusy ? '…' : <IconCamera />}
            </button>
          ) : null}
        </span>
      </td>
    </tr>
  )
}

export const TodayRow = memo(Row)
