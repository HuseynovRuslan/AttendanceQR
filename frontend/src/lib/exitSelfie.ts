/**
 * «Çıxış selfisi» — how the exit face check on a day reads for a manager, as data (the codebase keeps its decisions in
 * plain functions so a node test can pin them).
 *
 * The rule that shapes it: a missing selfie is never a match. «No photo» has its own words and the phone's reason, a
 * check that could not be made says so, and only «Ok» gets the tick. A verdict that is not a match keeps its words,
 * because that is the row somebody has to read; a match is a tick and a number, as the arrival's is on the board.
 */

import { faceIsFlagged } from '../components/FaceFlagBadge'

/** Why there is no exit selfie, in words — ExitPhotoMissing on the server (the phone's camera answer, or the server's). */
const MISSING: Record<string, string> = {
  left: 'skan ekranı şəkil çəkilməmiş bağlandı',
  unsupported: 'telefonda kamera dəstəklənmir',
  busy: 'kamera başqa proqramla məşğul idi',
  denied: 'kameraya icazə verilmədi',
  notfound: 'telefonda ön kamera tapılmadı',
  noframe: 'kamera görüntü vermədi',
  timeout: 'kamera vaxtında açılmadı',
  error: 'kamera xətası',
  notsent: 'telefon şəkil göndərmədi',
  invalid: 'göndərilən şəkil yararsız idi',
  notstored: 'şəkil serverdə saxlanmadı',
  uploadfailed: 'şəkil yaddaşa yüklənə bilmədi',
}

export function exitPhotoMissingText(code?: string | null): string {
  return (code && MISSING[code]) || 'səbəb məlum deyil'
}

export type ExitCheckTone = 'ok' | 'flag' | 'missing' | 'muted' | 'pending'

export interface ExitCheckView {
  tone: ExitCheckTone
  /** Short, for the board. */
  text: string
  /** The whole sentence — the tooltip, and what a screen reader says. */
  title: string
  /** The photograph may be opened: any selfie in storage, whatever its verdict — a match included (owner's decision,
   *  08.12.2026), and one still waiting for its check — while the company has the module on. Never where there is no
   *  selfie, nor while it is still in the upload queue. The server enforces the same, with the photo right and the
   *  caller's scope — this only decides whether the button is drawn. */
  canOpen: boolean
}

const FLAGGED = new Set(['Mismatch', 'MultiFace', 'NoFace'])

export function exitCheckIsFlagged(status?: string | null): boolean {
  return !!status && FLAGGED.has(status)
}

/**
 * «Üzü uyğun gəlməyənlər» on the today board: the arrival's face OR the departure's. Counting the arrival alone, the chip
 * read 0 while three exits were flagged and told a manager there was nothing to look at. Where the exit check never
 * applied its verdict is null, and the count is what it always was.
 */
export function dayFaceFlagged(row: { faceMatchStatus?: string | null; checkOutFaceMatchStatus?: string | null }): boolean {
  return faceIsFlagged(row.faceMatchStatus) || exitCheckIsFlagged(row.checkOutFaceMatchStatus)
}

/**
 * @param status   the exit's verdict; null/undefined where the check did not apply (module off then, exempt person)
 * @param missing  why there is no selfie (ExitPhotoMissing code), if there is none
 * @param hasPhoto the selfie is in storage
 * @param moduleOn the company has the module on now
 */
export function exitCheckView(
  status: string | null | undefined,
  score: number | null | undefined,
  missing: string | null | undefined,
  hasPhoto: boolean,
  moduleOn: boolean,
): ExitCheckView | null {
  if (!status) return null
  const pct = typeof score === 'number' ? `${score}%` : ''
  // A verdict means the selfie reached storage first (CheckOutPhotoWorker uploads, then compares).
  const open = hasPhoto && moduleOn
  switch (status) {
    case 'Ok':
      return { tone: 'ok', text: pct ? `✓ ${pct}` : '✓', title: `Çıxış şəkli: üz uyğundur${pct ? ` — ${pct}` : ''}`, canOpen: open }
    case 'Mismatch':
      return {
        tone: 'flag', text: pct ? `Uyğunsuz ${pct}` : 'Uyğunsuz',
        title: `Çıxış şəkli: üz referans şəkillə uyğun gəlmir${pct ? ` — ${pct}` : ''}`, canOpen: open,
      }
    case 'MultiFace':
      return { tone: 'flag', text: 'Çoxlu üz', title: 'Çıxış şəklində bir neçə üz var', canOpen: open }
    case 'NoFace':
      return { tone: 'flag', text: 'Üz yoxdur', title: 'Çıxış şəklində üz tapılmadı', canOpen: open }
    case 'NoReference':
      return { tone: 'muted', text: 'Referans yox', title: 'Çıxış şəkli müqayisə olunmadı: işçinin referans şəkli yoxdur', canOpen: open }
    case 'Skipped':
      return {
        tone: 'muted', text: 'Müqayisəsiz',
        title: 'Çıxış şəkli müqayisə olunmayıb: işçi buna razılıq verməyib — şəklə özünüz baxın', canOpen: open,
      }
    case 'Error':
      return { tone: 'muted', text: 'Yoxlanmadı', title: 'Çıxış şəkli: üz yoxlaması alınmadı — xidmət cavab vermədi', canOpen: open }
    default:
      // NotChecked: either the selfie is missing (its reason says why), or it waits for the check — or, the module
      // switched off since, it will not be checked at all. None of the three is a match. A selfie that waits may be in
      // storage already (the worker uploads first; with no face service it stays «not checked» there for a manager's
      // eye): then it opens like any other.
      if (missing)
        return { tone: 'missing', text: 'Şəkil yoxdur', title: `Çıxış şəkli yoxdur: ${exitPhotoMissingText(missing)}`, canOpen: false }
      return moduleOn
        ? { tone: 'pending', text: 'Yoxlanılır', title: 'Çıxış şəkli üz yoxlamasını gözləyir', canOpen: open }
        : { tone: 'muted', text: 'Yoxlanmayıb', title: 'Çıxış şəkli üz yoxlamasından keçməyib', canOpen: false }
  }
}

/** The admin theme's colours for each tone (theme.css tokens). */
export const EXIT_TONE_STYLE: Record<ExitCheckTone, { background: string; color: string }> = {
  ok: { background: 'var(--ok-bg, var(--leaf-bg))', color: 'var(--ok-t, var(--leaf-d))' },
  flag: { background: 'var(--clay-bg, #FDECEA)', color: 'var(--bad-t, var(--clay, #B91C1C))' },
  missing: { background: 'var(--amber-bg)', color: 'var(--warn-t, var(--amber))' },
  muted: { background: 'var(--c100)', color: 'var(--c500)' },
  pending: { background: 'var(--c100)', color: 'var(--c500)' },
}
