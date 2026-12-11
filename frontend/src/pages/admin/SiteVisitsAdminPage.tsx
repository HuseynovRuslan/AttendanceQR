import { useCallback, useEffect, useId, useRef, useState } from 'react'
import { useHolds, useScopedRole } from '../../auth/AccessContext'
import { EmployeeLink } from '../../components/EmployeeLink'
import { PhotoCompareModal } from '../../components/PhotoCompareModal'
import { IconCamera, IconCheck, IconMapPin, IconX } from '../../components/icons'
import { getMyLocations, type LocationDto } from '../../api/admin'
import { getStructures } from '../../api/access'
import {
  getSiteVisitPhoto, getSiteVisitReviewCount, getSiteVisits, reviewSiteVisit,
  type SiteVisit, type SiteVisitFilter, type SiteVisitList,
} from '../../api/siteVisits'
import { fmtDateTime, fmtTime } from '../../lib/format'
import { companyToday } from '../../lib/hourlyLeave'
import { listFailureText } from '../../lib/listFailure'
import { errorOf, NOTE_MAX } from '../../lib/siteVisits'
import { SiteVisitsMap } from './SiteVisitsMap'
import { faceReason, LATE_SYNC_TEXT, reviewErrorText, STATUS_BADGE, STATUS_TEXT } from './siteVisitText'

const FILTERS: { key: SiteVisitFilter; label: string }[] = [
  { key: 'all', label: 'Hamısı' },
  { key: 'review', label: 'Baxılmalı' },
  { key: 'pending', label: 'Üz yoxlanılır' },
  { key: 'verified', label: 'Üz təsdiqlənib' },
  { key: 'approved', label: 'Rəhbər təsdiqləyib' },
  { key: 'rejected', label: 'Rədd edilib' },
]

/** The server's own limit on a range (AdminSiteVisitsController.List). */
const MAX_RANGE_DAYS = 92

function daysBetween(from: string, to: string): number {
  return Math.round((Date.parse(`${to}T00:00:00Z`) - Date.parse(`${from}T00:00:00Z`)) / 86_400_000)
}

/**
 * «Ziyarətlər» — every site visit in the caller's reach, as a list and on a map, by person, structure, branch, date and
 * state; and the ones the face check could not confirm by itself, each waiting on a manager's decision.
 *
 * Who sees what is the server's answer («field_visits.view» by the branch the visit was recorded at). A selfie is
 * opened only for a visit with a reason to look («attendance.photos.view»), and deciding is «field_visits.manage».
 * Nothing here edits a visit's time, place or face verdict: a decision is added beside them.
 */
export function SiteVisitsAdminPage() {
  const role = useScopedRole('field_visits.view')
  const isAdmin = role === 'Admin'
  const mayManage = useHolds('field_visits.manage', true)
  const mayPhotos = useHolds('attendance.photos.view', true)

  const [filter, setFilter] = useState<SiteVisitFilter>('all')
  const [from, setFrom] = useState(companyToday(-6))
  const [to, setTo] = useState(companyToday())
  const [employeeId, setEmployeeId] = useState('')
  const [locationId, setLocationId] = useState('')
  const [structureId, setStructureId] = useState('')
  const [view, setView] = useState<'list' | 'map'>('list')
  const [data, setData] = useState<SiteVisitList | null>(null)
  const [failure, setFailure] = useState<string | null>(null)
  const [switchedOff, setSwitchedOff] = useState(false)
  const [notice, setNotice] = useState<{ kind: 'ok' | 'err'; text: string } | null>(null)
  const [deciding, setDeciding] = useState<{ id: string; approve: boolean } | null>(null)
  const [photo, setPhoto] = useState<{ visit: SiteVisit; visitUrl: string; referenceUrl: string | null } | null>(null)
  const [reviewCount, setReviewCount] = useState<number | null>(null)
  const [branches, setBranches] = useState<LocationDto[]>([])
  const [structures, setStructures] = useState<{ id: string; name: string }[]>([])
  // Everybody seen in any answer so far — the person filter's choices, which must not shrink to the one picked.
  const [people, setPeople] = useState<Map<string, string>>(new Map())
  const seq = useRef(0)

  const rangeProblem = !from || !to
    ? 'Tarix aralığını seçin.'
    : from > to
      ? 'Başlanğıc tarix son tarixdən sonra ola bilməz.'
      : daysBetween(from, to) > MAX_RANGE_DAYS
        ? `Ən çox ${MAX_RANGE_DAYS} günlük aralıq seçmək olar.`
        : null

  const load = useCallback(async () => {
    if (rangeProblem) return
    const mine = ++seq.current
    setFailure(null)
    try {
      const r = await getSiteVisits({
        from, to, status: filter,
        employeeId: employeeId || undefined, locationId: locationId || undefined, structureId: structureId || undefined,
      })
      if (mine !== seq.current) return
      if (r.status === 200 && r.data && 'items' in r.data) {
        const list = r.data
        setData(list)
        setSwitchedOff(false)
        setPeople((prev) => {
          const next = new Map(prev)
          for (const v of list.items) next.set(v.employeeId, v.employeeName)
          return next.size === prev.size ? prev : next
        })
        return
      }
      if (errorOf(r.data) === 'FeatureDisabled') {
        setSwitchedOff(true)
        return
      }
      setData(null)
      setFailure(listFailureText(r.status))
    } catch {
      if (mine !== seq.current) return
      setData(null)
      setFailure('Siyahı yüklənmədi — bağlantını yoxlayıb yenidən cəhd edin.')
    }
  }, [rangeProblem, from, to, filter, employeeId, locationId, structureId])

  const loadCount = useCallback(async () => {
    try {
      const r = await getSiteVisitReviewCount()
      if (r.status === 200 && r.data && 'count' in r.data) setReviewCount(r.data.count)
    } catch {
      /* the badge is a convenience; the list is the record */
    }
  }, [])

  useEffect(() => { void load() }, [load])
  useEffect(() => { void loadCount() }, [loadCount])

  useEffect(() => {
    getMyLocations().then(({ status, data: d }) => {
      if (status === 200 && Array.isArray(d)) setBranches(d)
    }).catch(() => {})
  }, [])

  // Structures are an administrator's list; a branch manager filters by their branches instead.
  useEffect(() => {
    if (!isAdmin) return
    getStructures().then(({ status, data: d }) => {
      if (status === 200 && d && Array.isArray(d.structures)) setStructures(d.structures.map((s) => ({ id: s.id, name: s.name })))
    }).catch(() => {})
  }, [isAdmin])

  async function openPhoto(v: SiteVisit) {
    setNotice(null)
    try {
      const r = await getSiteVisitPhoto(v.id)
      if (r.status === 200 && r.data && 'visitPhotoUrl' in r.data) {
        setPhoto({ visit: v, visitUrl: r.data.visitPhotoUrl, referenceUrl: r.data.referencePhotoUrl })
        return
      }
      const code = errorOf(r.data)
      setNotice({
        kind: 'err',
        text: code === 'PhotoExpired'
          ? 'Şəklin saxlanma müddəti bitib — şəkil silinib.'
          : code === 'NotFlagged'
            ? 'Üzü təsdiqlənmiş ziyarətin şəkli göstərilmir.'
            : 'Şəkil açılmadı. Yenidən cəhd edin.',
      })
    } catch {
      setNotice({ kind: 'err', text: 'Bağlantı alınmadı. Yenidən cəhd edin.' })
    }
  }

  function decided(approve: boolean) {
    setDeciding(null)
    setNotice({ kind: 'ok', text: approve ? 'Ziyarət təsdiqləndi.' : 'Ziyarət rədd edildi.' })
    void load()
    void loadCount()
  }

  if (switchedOff) {
    return (
      <div className="fb fb-info" role="status">
        <IconMapPin />
        <span>Ziyarət qeydi şirkətiniz üçün aktiv deyil. Əvvəl qeyd olunmuş ziyarətlər silinmir və dəyişmir.</span>
      </div>
    )
  }

  const rows = data?.items ?? null
  const personChoices = [...people.entries()].sort((a, b) => a[1].localeCompare(b[1], 'az'))

  return (
    <div>
      <div className="fb" style={{ marginBottom: 16, background: 'var(--c50, #f6f8f4)', color: 'var(--c500)' }}>
        <span>
          İşçi ziyarəti bir anlıq qeyd edir: yer, canlı selfi və qeyd. Üz etalon şəkillə uyğun gəlməyəndə, etalon şəkil
          olmayanda və ya yoxlama alınmayanda ziyarət <b>«Baxılmalı»</b> siyahısına düşür və qərarı rəhbər verir.
          Üzü təsdiqlənmiş ziyarətin şəkli heç kimə göstərilmir.
        </span>
      </div>

      {notice && (
        <div className={`fb ${notice.kind === 'ok' ? 'fb-ok' : 'fb-err'}`} role={notice.kind === 'ok' ? 'status' : 'alert'} style={{ marginBottom: 12 }}>
          {notice.kind === 'ok' ? <IconCheck /> : <IconX />}
          <span>{notice.text}</span>
        </div>
      )}

      <div className="chip-row" role="group" aria-label="Vəziyyətə görə">
        {FILTERS.map((f) => (
          <button
            key={f.key} type="button" aria-pressed={filter === f.key}
            className={`chip${filter === f.key ? ' active' : ''}`}
            onClick={() => { setDeciding(null); setFilter(f.key) }}
          >
            {f.label}
            {f.key === 'review' && reviewCount != null && reviewCount > 0 && ` (${reviewCount})`}
          </button>
        ))}
      </div>

      <div style={{ display: 'flex', flexWrap: 'wrap', gap: 12, marginBottom: 14, alignItems: 'flex-end' }}>
        <label style={{ minWidth: 150 }}>
          <span className="form-label">Tarixdən</span>
          <input className="inp" type="date" value={from} max={to || undefined} onChange={(e) => setFrom(e.target.value)} />
        </label>
        <label style={{ minWidth: 150 }}>
          <span className="form-label">Tarixədək</span>
          <input className="inp" type="date" value={to} min={from || undefined} onChange={(e) => setTo(e.target.value)} />
        </label>
        <label style={{ minWidth: 180 }}>
          <span className="form-label">İşçi</span>
          <select className="inp" value={employeeId} onChange={(e) => setEmployeeId(e.target.value)}>
            <option value="">Hamısı</option>
            {personChoices.map(([id, name]) => <option key={id} value={id}>{name}</option>)}
          </select>
        </label>
        {isAdmin && structures.length > 0 && (
          <label style={{ minWidth: 180 }}>
            <span className="form-label">Struktur</span>
            <select className="inp" value={structureId} onChange={(e) => setStructureId(e.target.value)}>
              <option value="">Hamısı</option>
              {structures.map((s) => <option key={s.id} value={s.id}>{s.name}</option>)}
            </select>
          </label>
        )}
        <label style={{ minWidth: 180 }}>
          <span className="form-label">Filial</span>
          <select className="inp" value={locationId} onChange={(e) => setLocationId(e.target.value)}>
            <option value="">Hamısı</option>
            {branches.map((b) => <option key={b.id} value={b.id}>{b.name}</option>)}
          </select>
        </label>
        <div className="chip-row" role="group" aria-label="Görünüş" style={{ marginBottom: 0 }}>
          <button type="button" aria-pressed={view === 'list'} className={`chip${view === 'list' ? ' active' : ''}`} onClick={() => setView('list')}>
            Siyahı
          </button>
          <button type="button" aria-pressed={view === 'map'} className={`chip${view === 'map' ? ' active' : ''}`} onClick={() => setView('map')}>
            Xəritə
          </button>
        </div>
      </div>

      {rangeProblem && (
        <div className="fb fb-err" role="alert" style={{ marginBottom: 12 }}>
          <IconX />
          <span>{rangeProblem}</span>
        </div>
      )}

      {failure && (
        <div className="fb fb-err" role="alert" style={{ marginBottom: 12 }}>
          <IconX />
          <span>
            {failure}{' '}
            <button type="button" className="btn btn-ghost btn-sm" onClick={() => void load()}>Yenidən cəhd et</button>
          </span>
        </div>
      )}

      {data?.truncated && (
        <p className="muted" style={{ fontSize: 12, marginBottom: 8 }}>
          Çox ziyarət var — yalnız ən yeni {data.items.length} göstərilir. Tarix aralığını daraldın.
        </p>
      )}

      {view === 'map' && rows && rows.length > 0 && (
        <SiteVisitsMap visits={rows} onPick={(id) => { setView('list'); setTimeout(() => document.getElementById(`visit-${id}`)?.scrollIntoView({ block: 'center' }), 0) }} />
      )}

      <div className="tbl-wrap tbl-cards">
        <table>
          <thead>
            <tr>
              <th>İşçi</th>
              <th>Vaxt</th>
              <th>Yer</th>
              <th>Qeyd</th>
              <th>Vəziyyət</th>
              <th style={{ textAlign: 'right' }}>Əməliyyat</th>
            </tr>
          </thead>
          <tbody>
            {rows === null && !failure && !rangeProblem && (
              <tr>
                <td colSpan={6} className="muted" style={{ textAlign: 'center', padding: 28 }} aria-busy="true">Yüklənir…</td>
              </tr>
            )}
            {rows?.map((v) => (
              <Row
                key={v.id} visit={v} mayManage={mayManage} mayPhotos={mayPhotos}
                deciding={deciding?.id === v.id ? deciding.approve : null}
                onDecide={(approve) => { setNotice(null); setDeciding({ id: v.id, approve }) }}
                onClose={() => setDeciding(null)}
                onDecided={decided}
                onStale={(text) => { setDeciding(null); setNotice({ kind: 'err', text }); void load(); void loadCount() }}
                onPhoto={() => void openPhoto(v)}
              />
            ))}
            {rows !== null && rows.length === 0 && (
              <tr>
                <td colSpan={6} className="muted" style={{ textAlign: 'center', padding: 28 }}>
                  {filter === 'review' ? 'Qərar gözləyən ziyarət yoxdur.' : 'Bu seçimə uyğun ziyarət yoxdur.'}
                </td>
              </tr>
            )}
          </tbody>
        </table>
      </div>

      {photo && (
        <PhotoCompareModal
          title={`${photo.visit.employeeName} — ${fmtDateTime(photo.visit.visitedAtUtc)}`}
          referenceUrl={photo.referenceUrl}
          checkInUrl={photo.visitUrl}
          checkInTakenAtUtc={photo.visit.visitedAtUtc}
          photoCaption="Ziyarət"
          onClose={() => setPhoto(null)}
        />
      )}
    </div>
  )
}

function Row({ visit: v, mayManage, mayPhotos, deciding, onDecide, onClose, onDecided, onStale, onPhoto }: {
  visit: SiteVisit
  mayManage: boolean
  mayPhotos: boolean
  deciding: boolean | null
  onDecide: (approve: boolean) => void
  onClose: () => void
  onDecided: (approve: boolean) => void
  onStale: (text: string) => void
  onPhoto: () => void
}) {
  const reason = faceReason(v)
  const open = v.review === 'None' && v.status !== 'Verified'
  const maps = `https://www.google.com/maps?q=${v.latitude},${v.longitude}`
  // Each cell's content is ONE block: below the phone breakpoint a labelled cell is a flex row (theme.css, .tbl-cards),
  // and loose children became side-by-side columns there — a review note one letter wide, the page wider than the
  // phone (seen at 360 px). One block keeps the label on the left and the lines stacked on the right.
  return (
    <>
      <tr id={`visit-${v.id}`}>
        <td data-label="İşçi" style={{ fontWeight: 700, color: 'var(--c900)' }}>
          <div>
            <EmployeeLink id={v.employeeId} name={v.employeeName} />
            {(v.position || v.locationName) && (
              <div className="muted" style={{ fontSize: 12, fontWeight: 500 }}>
                {[v.position, v.locationName].filter(Boolean).join(', ')}
              </div>
            )}
          </div>
        </td>
        <td data-label="Vaxt">
          <div>
            <span className="mono" style={{ whiteSpace: 'nowrap' }}>{fmtDateTime(v.visitedAtUtc)}</span>
            {v.wasOffline && (
              <div className="muted" style={{ fontSize: 12 }}>İnternetsiz qeyd olunub, {fmtDateTime(v.receivedAtUtc)}-da göndərilib</div>
            )}
            {v.clockAdjusted && (
              <div style={{ fontSize: 12, color: 'var(--clay)' }}>Telefonun saatı etibarsız idi — server vaxtı yazılıb</div>
            )}
            {v.faceCheckedAtUtc && v.wasOffline && (
              <div className="muted" style={{ fontSize: 12 }}>Üz yoxlandı: {fmtTime(v.faceCheckedAtUtc)}</div>
            )}
          </div>
        </td>
        <td data-label="Yer">
          <div>
            <a href={maps} target="_blank" rel="noopener noreferrer" className="link" style={{ whiteSpace: 'nowrap' }}>Xəritədə aç</a>
            <div className="muted" style={{ fontSize: 12 }}>
              {v.accuracyMeters != null ? `±${Math.round(v.accuracyMeters)} m` : 'dəqiqlik bilinmir'}
            </div>
            {v.lowAccuracy && <div style={{ fontSize: 12, color: 'var(--clay)' }}>Yer dəqiq deyil</div>}
          </div>
        </td>
        <td data-label="Qeyd">
          {/* The width limit on the block, not the cell: on a phone the cell is the card's full row, and a capped cell
              left that row — and its divider — short of the others. */}
          <div style={{ maxWidth: 280, overflowWrap: 'anywhere' }}>{v.note ?? <span className="muted">—</span>}</div>
        </td>
        <td data-label="Vəziyyət">
          <div style={{ minWidth: 0, overflowWrap: 'anywhere' }}>
            <span className={`badge ${STATUS_BADGE[v.status]}`}>{STATUS_TEXT[v.status]}</span>
            {reason && v.status !== 'Verified' && <div style={{ fontSize: 12, marginTop: 4 }}>{reason}</div>}
            {/* A late send waits for a decision even with a matching face — the reason has to be on the row. */}
            {v.syncedLate && <div style={{ fontSize: 12, marginTop: 4, color: 'var(--clay)' }}>{LATE_SYNC_TEXT}</div>}
            {v.reviewedByName && <div className="muted" style={{ fontSize: 12, marginTop: 2 }}>Qərar: {v.reviewedByName}</div>}
            {v.reviewNote && <div style={{ fontSize: 12, marginTop: 2 }}>«{v.reviewNote}»</div>}
          </div>
        </td>
        <td data-label="" style={{ textAlign: 'right' }}>
          <div style={{ display: 'inline-flex', flexWrap: 'wrap', gap: 8, justifyContent: 'flex-end' }}>
            {mayPhotos && v.photoAvailable && (
              <button type="button" className="btn btn-sm" onClick={onPhoto}>
                <IconCamera /> Şəkli gör
              </button>
            )}
            {mayPhotos && v.photoExpired && v.status !== 'Verified' && (
              <span className="muted" style={{ fontSize: 12 }}>Şəkil silinib (saxlama müddəti)</span>
            )}
            {open && v.own && <span className="muted" style={{ fontSize: 12 }}>Sizin ziyarətiniz — başqası qərar verir</span>}
            {open && !v.own && mayManage && deciding === null && (
              <>
                <button type="button" className="btn btn-primary btn-sm" onClick={() => onDecide(true)}>
                  <IconCheck /> Təsdiqlə
                </button>
                <button type="button" className="btn btn-ghost-danger btn-sm" onClick={() => onDecide(false)}>
                  <IconX /> Rədd et
                </button>
              </>
            )}
          </div>
        </td>
      </tr>
      {deciding !== null && (
        <tr>
          <td colSpan={6} style={{ background: 'var(--c50)' }}>
            <DecisionPanel visit={v} approve={deciding} onClose={onClose} onDecided={onDecided} onStale={onStale} />
          </td>
        </tr>
      )}
    </>
  )
}

function DecisionPanel({ visit, approve, onClose, onDecided, onStale }: {
  visit: SiteVisit
  approve: boolean
  onClose: () => void
  onDecided: (approve: boolean) => void
  onStale: (text: string) => void
}) {
  const [note, setNote] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const noteId = useId()
  const errId = useId()

  async function submit(e: React.FormEvent) {
    e.preventDefault()
    const clean = note.trim()
    if (!approve && clean.length < 3) {
      setError(reviewErrorText('NoteRequired'))
      return
    }
    setBusy(true)
    setError(null)
    try {
      const r = await reviewSiteVisit(visit.id, { approve, note: clean || undefined })
      if (r.status === 200) {
        onDecided(approve)
        return
      }
      const code = errorOf(r.data)
      if (r.status === 409 || r.status === 404 || code === 'OwnVisit') onStale(reviewErrorText(code))
      else setError(reviewErrorText(code))
    } catch {
      setError('Bağlantı alınmadı. Yenidən cəhd edin.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <form onSubmit={submit} style={{ display: 'flex', flexDirection: 'column', gap: 10, padding: 4 }} noValidate>
      <div style={{ fontWeight: 700 }}>
        {approve ? 'Ziyarəti təsdiqləyin' : 'Ziyarəti rədd edin'} — {visit.employeeName}, {fmtDateTime(visit.visitedAtUtc)}
      </div>
      <label htmlFor={noteId} className="form-label" style={{ marginBottom: 0 }}>
        {approve ? 'Qeyd (istəyə görə)' : 'Səbəb (işçi görəcək)'}
      </label>
      <textarea
        id={noteId} className="inp" rows={2} maxLength={NOTE_MAX} value={note}
        onChange={(e) => setNote(e.target.value)}
        aria-invalid={error ? true : undefined} aria-describedby={error ? errId : undefined}
      />
      {error && <div id={errId} className="fb fb-err" role="alert"><IconX /><span>{error}</span></div>}
      <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
        <button type="submit" className={`btn btn-sm ${approve ? 'btn-primary' : 'btn-danger'}`} disabled={busy}>
          {busy ? 'Göndərilir…' : approve ? 'Təsdiqlə' : 'Rədd et'}
        </button>
        <button type="button" className="btn btn-ghost btn-sm" onClick={onClose} disabled={busy}>Ləğv et</button>
      </div>
    </form>
  )
}
