import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react'

/**
 * The owner's rule of 2026-10-15: a correction to somebody's attendance says why, and the why goes into the
 * audit line beside the change. One dialog for every correction — edit, add a day, close forgotten days,
 * undo a check-out, delete, a Qayıb put on or taken off, a forgotten check-out decided, a day voided — and
 * it doubles as the confirmation the screens used to ask with window.confirm, so a correction is still one
 * decision, not two.
 *
 * The presets are the reasons that actually come up; anything else is typed. A screen whose corrections
 * have reasons of their own (a Qayıb, a voided day) passes its own.
 */
const PRESETS = [
  'Çıxış vurmağı unudub',
  'Telefon və ya internet problemi — skan edə bilmədi',
  'Səhv və ya təkrar skan',
  'Rəhbərin təsdiqi ilə',
]

/**
 * DAT-001: the longest one stretch of work — and one day's stretches together — the server lets anybody write by hand
 * (ManualTimeRules.MaxSpanHours): the 24-hour duty and four hours of handover. Only for the words below; the server decides.
 */
export const MAX_SPAN_HOURS = 28

/** What the refusals mean, for every screen that corrects attendance. */
export const CORRECTION_ERROR: Record<string, string> = {
  ReasonRequired: 'Səbəbi yazın — ən azı 3 hərf.',
  OwnAttendance: 'Öz davamiyyətinizə düzəliş edə bilməzsiniz — bunu başqa admin və ya rəhbəriniz edir.',
  // One's own day where nobody else could correct it (the single-admin rule of 2026-10-16).
  SelfCorrectionNeedsApproval: 'Şirkətinizdə öz düzəlişi ikinci təsdiq istəyir — günü profildən düzəldin, düzəliş təsdiqə gedəcək.',
  NotAnApprover: 'Bu düzəlişi təsdiqləmək sizin hüququnuz deyil.',
  RecordChanged: 'Gün sorğudan sonra dəyişib — heç nə tətbiq olunmadı. Düzəliş yenidən istənməlidir.',
  // Undoing a check-out while a later stretch of the same day is still open would check the person in twice.
  AnotherBlockOpen: 'Bu gün işçinin başqa açıq girişi var — əvvəlcə o girişi bağlayın və ya silin, sonra bu çıxışı silin.',
  AlreadyReviewed: 'Bu sorğuya artıq qərar verilib.',
  // DAT-001: a day nobody could have worked — refused by the server, whatever the screen sends.
  SpanTooLong: `Bir qeyd ${MAX_SPAN_HOURS} saatdan uzun ola bilməz — giriş və çıxışın tarixini yoxlayın.`,
  CheckInOutsideDay:
    'Giriş vaxtı qeydin gününə aid deyil. Giriş həmin gün olmalıdır: gecə növbəsində ən gec növbəti gün saat 12:00-dək, '
    + 'çıxışı yazılan qeyddə ən tez əvvəlki gün saat 12:00-dan. Çıxışı yazılmayan (açıq) qeydin girişi qeydin günündən tez ola bilməz '
    + '— belə qeydi girişin olduğu günə yazın.',
  OverlapsAnotherRecord:
    'Bu vaxt işçinin başqa qeydi ilə üst-üstə düşür — əvvəlcə o qeydi düzəldin. Həmin gün çıxışı yazılmamış (açıq) qeyd '
    + 'varsa, növbəti skan onu bu vaxtın üstündən bağlaya bilər: əvvəlcə onun real çıxış vaxtını yazın.',
  DayTooLong:
    `Bu günün qeydləri və sahə ziyarətləri birlikdə ${MAX_SPAN_HOURS} saatdan çox olur — saatları yoxlayın. `
    + 'Gecə növbəsi səhv tarixdə yazılıbsa, o qeydi silin və növbəni başladığı günə əlavə edin.',
  NoApprover: 'İkinci təsdiq üçün təsdiq hüququ olan başqa şəxs lazımdır — «Səlahiyyətlər»də birinə «Öz düzəlişini təsdiqləmək» verin.',
  // DAT-001: another write of the same person (a scan, another admin's correction) held their days too long — nothing was
  // written, and the same press a moment later is judged on the day as it then is.
  PersonBusy: 'Bu işçinin qeydləri bu an başqa əməliyyatla yazılır — heç nə dəyişmədi. Bir neçə saniyədən sonra yenidən cəhd edin.',
  // 08.12.2026 (the owner's item 2): a void only for a CLOSED record of a PAST day — a voided open or today's record
  // would take the person's next real scans with it.
  VoidOpenRecord:
    'Açıq qeydi ləğv etmək olmaz — işçinin növbəti real skanları ona yazılardı. Gün bitəndən sonra, çıxışı yazılmış qeydi ləğv edin; '
    + 'indi xəbərdarlıq göndərə bilərsiniz.',
  VoidTodayRecord:
    'Bugünkü qeydi ləğv etmək olmaz — işçinin bu günün qalan skanları qəbul olunmazdı. Sabah ləğv edin; indi xəbərdarlıq göndərə bilərsiniz.',
  AlreadyVoided: 'Qeyd ləğv edilib — əvvəlcə onu bərpa edin, sonra düzəldin.',
  // The review list (AttendanceReview): decided meanwhile, or the time missing.
  NotWaitingForReview: 'Bu qeyd artıq yoxlama gözləmir — siyahını yeniləyin.',
  CheckOutRequired: 'Real çıxış vaxtını yazın.',
  // The kept scans (KeptScan, 08.12.2026 round 2): decided meanwhile, or what the decision needs has changed.
  AlreadyResolved: 'Bu skana artıq qərar verilib — siyahını yeniləyin.',
  KeptScanNotFound: 'Skan tapılmadı — siyahını yeniləyin.',
  RelatedRecordMissing: 'Skanın aid olduğu qeyd artıq yoxdur — «Yeni blok» seçin və ya rədd edin.',
  AnotherStretchOpen:
    'Bu gün işçinin çıxışı yazılmamış (açıq) qeydi var — əvvəlcə onun real çıxış vaxtını yazın, '
    + 'və ya yeni blok üçün çıxış vaxtını da yazın.',
}

/**
 * The same refusals on the screens that only DECIDE a request (a forgotten check-out, a self-correction): nothing there
 * can be edited, so the words say what to do with the request — the request is what would make the impossible day.
 */
export const DECISION_ERROR: Record<string, string> = {
  ...CORRECTION_ERROR,
  SpanTooLong: `Tələb ${MAX_SPAN_HOURS} saatdan uzun qeyd yaradır — rədd edin və günü real vaxtla bağlayın.`,
  CheckInOutsideDay: 'Tələbdəki giriş vaxtı qeydin gününə aid deyil — rədd edin və günü real vaxtla düzəldin.',
  OverlapsAnotherRecord:
    'Tələb işçinin başqa qeydi ilə üst-üstə düşən gün yaradır — rədd edin və ya əvvəlcə o qeydi düzəldin. Həmin gün çıxışı '
    + 'yazılmamış (açıq) qeyd varsa, əvvəlcə onun real çıxış vaxtını yazın.',
  DayTooLong: `Tələb bu günün qeydlərini birlikdə ${MAX_SPAN_HOURS} saatdan çox edir — rədd edin və günü real vaxtla bağlayın.`,
}

/**
 * The same refusals for «Çıxışı sil». Undoing a check-out leaves the stretch open until the person's next scan, and a
 * scan's check-out judges no length — so the way out is never another date, it is the real check-out typed instead.
 */
export const UNDO_ERROR: Record<string, string> = {
  CheckInOutsideDay:
    'Bu qeydin girişi öz gününə aid deyil: çıxışı silinsə, növbəti skan onu bağlayanda gün həddən uzun ola bilər. '
    + 'Çıxışı silmək əvəzinə real çıxış vaxtını yazın.',
  OverlapsAnotherRecord:
    'Çıxışı silinsə, qeyd yenidən açıq qalar və növbəti skan onu işçinin sonrakı qeydinin üstündən bağlaya bilər. '
    + 'Çıxışı silmək əvəzinə real çıxış vaxtını yazın.',
}

/** The words for a correction that was not made, naming who can make it when the server says (one's own day). */
export function correctionError(data: unknown, fallback: string, messages: Record<string, string> = CORRECTION_ERROR): string {
  const d = data && typeof data === 'object' ? (data as { error?: unknown; correctors?: unknown }) : null
  const code = typeof d?.error === 'string' ? d.error : ''
  const names = Array.isArray(d?.correctors) ? (d!.correctors as string[]) : []
  if (code === 'OwnAttendance' && names.length > 0)
    return `Öz gününüzü düzəldə bilməzsiniz — bu günü ${names.join(', ')} düzəldə bilər.`
  return messages[code] ?? fallback
}

/** A correction to one's own day that the company has sent for a second approval. */
export const AWAITING_APPROVAL = 'Düzəliş təsdiqə göndərildi — ikinci şəxs təsdiqləyəndə tətbiq olunacaq.'

interface AskOptions {
  title: string
  detail?: string
  confirmLabel?: string
  /** For a confirm button that itself says «ləğv et» (voiding a day) — two «Ləğv et» side by side is a trap. */
  cancelLabel?: string
  danger?: boolean
  presets?: string[]
}

/** `ask` resolves to the reason, or null when the dialog was dismissed. Render `dialog` once in the page. */
export function useCorrectionReason(): { ask: (o: AskOptions) => Promise<string | null>; dialog: ReactNode } {
  const [pending, setPending] = useState<(AskOptions & { resolve: (r: string | null) => void }) | null>(null)
  const ask = useCallback(
    (o: AskOptions) => new Promise<string | null>((resolve) => setPending({ ...o, resolve })),
    [],
  )
  const dialog = pending ? (
    <ReasonDialog
      {...pending}
      onDone={(reason) => {
        pending.resolve(reason)
        setPending(null)
      }}
    />
  ) : null
  return { ask, dialog }
}

function ReasonDialog({
  title, detail, confirmLabel = 'Təsdiq et', cancelLabel = 'Ləğv et', danger, presets = PRESETS, onDone,
}: AskOptions & { onDone: (reason: string | null) => void }) {
  const [text, setText] = useState('')
  const input = useRef<HTMLTextAreaElement>(null)
  const done = useRef(onDone)
  done.current = onDone

  useEffect(() => {
    input.current?.focus()
    // Capture phase, and the Escape stops here: the dialog can open over another modal (the photo
    // comparison) whose own Escape would otherwise close both at once.
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape') return
      e.stopPropagation()
      done.current(null)
    }
    window.addEventListener('keydown', onKey, true)
    return () => window.removeEventListener('keydown', onKey, true)
  }, [])

  const trimmed = text.trim()
  const valid = trimmed.length >= 3 && trimmed.length <= 500

  return (
    <div className="acc-modal-backdrop" onClick={() => onDone(null)}>
      <div className="acc-modal" role="dialog" aria-modal="true" aria-label={title} onClick={(e) => e.stopPropagation()}>
        <h3 className="acc-modal-title">{title}</h3>
        {detail && <p className="acc-modal-detail">{detail}</p>}
        <label className="acc-label" htmlFor="correction-reason">
          Səbəb <span className="muted">— məcburidir, jurnala yazılır</span>
        </label>
        <div className="acc-chips">
          {presets.map((p) => (
            <button
              key={p}
              type="button"
              className={`acc-chip${trimmed === p ? ' on' : ''}`}
              onClick={() => setText(p)}
            >
              {p}
            </button>
          ))}
        </div>
        <textarea
          id="correction-reason"
          ref={input}
          className="inp acc-reason"
          rows={3}
          maxLength={500}
          value={text}
          onChange={(e) => setText(e.target.value)}
          placeholder="Və ya öz sözlərinizlə yazın…"
        />
        <div className="acc-modal-foot">
          <button type="button" className="btn btn-sm" onClick={() => onDone(null)}>
            {cancelLabel}
          </button>
          <button
            type="button"
            className={`btn btn-sm ${danger ? 'btn-danger' : 'btn-primary'}`}
            disabled={!valid}
            onClick={() => onDone(trimmed)}
          >
            {confirmLabel}
          </button>
        </div>
      </div>
    </div>
  )
}
