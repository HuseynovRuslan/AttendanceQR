import { useEffect, useState } from 'react'
import {
  adoptPosition,
  createPosition,
  deletePosition,
  getPositions,
  mergePositions,
  renamePosition,
  type JobPosition,
} from '../../api/positions'
import { IconCheck, IconTrash, IconX } from '../../components/icons'
import { asAnswer } from '../../lib/asAnswer'
import { listFailureText } from '../../lib/listFailure'

/**
 * The company's job titles.
 *
 * This exists because position was free text: one job ended up as "Layihə Rəhəri", "Layihə rəhbəri"
 * and "Layihə Meneceri", and every report or ballot rule that groups by position counted them as
 * three. The catalogue stops new duplicates; merging cleans up the ones already in the data.
 */
export function PositionsPage() {
  const [rows, setRows] = useState<JobPosition[]>([])
  /** How the list request ended; null until its first answer. */
  const [listStatus, setListStatus] = useState<number | null>(null)
  const [draft, setDraft] = useState('')
  const [busy, setBusy] = useState(false)
  const [msg, setMsg] = useState<string | null>(null)
  const [err, setErr] = useState<string | null>(null)
  const [editing, setEditing] = useState<string | null>(null)
  const [editName, setEditName] = useState('')
  const [mergeFrom, setMergeFrom] = useState<string | null>(null)
  const [mergeInto, setMergeInto] = useState('')

  async function load() {
    const { status, data } = await asAnswer(getPositions())
    if (status === 200 && Array.isArray(data)) setRows(data)
    setListStatus(status)
  }

  useEffect(() => { void load() }, [])

  function reset(message?: string) {
    setEditing(null)
    setMergeFrom(null)
    setMergeInto('')
    setBusy(false)
    setErr(null)
    if (message) setMsg(message)
  }

  async function add() {
    const name = draft.trim()
    if (!name) return
    setBusy(true)
    setMsg(null)
    setErr(null)
    const { status } = await asAnswer(createPosition(name))
    setBusy(false)
    if (status === 200) { setDraft(''); setMsg(`«${name}» əlavə edildi`); void load() }
    else if (status === 409) setErr('Bu vəzifə artıq var')
    else setErr('Əlavə edilmədi')
  }

  async function saveRename(row: JobPosition) {
    const name = editName.trim()
    if (!row.id || !name || name === row.name) { reset(); return }
    const target = rows.find((r) => r.name === name)
    if (target && !window.confirm(
      `«${name}» artıq var. «${row.name}» vəzifəsindəki ${row.count} işçi «${name}» vəzifəsinə keçiriləcək və «${row.name}» silinəcək.\n\nDavam edilsin?`,
    )) return
    setBusy(true)
    const { status, data } = await asAnswer(renamePosition(row.id, name))
    if (status === 200 && data && 'merged' in data) {
      reset(data.merged ? `${data.movedEmployees} işçi «${name}» vəzifəsinə keçirildi` : `Ad dəyişdirildi: «${name}»`)
      void load()
    } else { setBusy(false); setErr('Dəyişdirilmədi') }
  }

  async function doMerge(row: JobPosition) {
    const into = mergeInto.trim()
    if (!into || into === row.name) return
    if (!window.confirm(
      `«${row.name}» vəzifəsindəki ${row.count} işçi «${into}» vəzifəsinə keçiriləcək və «${row.name}» siyahıdan silinəcək.\n\nDavam edilsin?`,
    )) return
    setBusy(true)
    const { status, data } = await asAnswer(mergePositions(row.name, into))
    if (status === 200 && data && 'movedEmployees' in data) {
      reset(`${data.movedEmployees} işçi «${into}» vəzifəsinə keçirildi`)
      void load()
    } else { setBusy(false); setErr('Birləşdirilmədi') }
  }

  async function remove(row: JobPosition) {
    if (!row.id) return
    if (!window.confirm(`«${row.name}» siyahıdan silinsin?`)) return
    setBusy(true)
    const { status, data } = await asAnswer(deletePosition(row.id))
    setBusy(false)
    if (status === 200) { setMsg(`«${row.name}» silindi`); void load() }
    else setErr(data && 'employees' in data && data.employees
      ? `Bu vəzifədə ${data.employees} işçi var — əvvəlcə başqa vəzifəyə birləşdirin`
      : 'Silinmədi')
  }

  async function adopt(row: JobPosition) {
    setBusy(true)
    setMsg(null)
    setErr(null)
    const { status } = await asAnswer(adoptPosition(row.name))
    setBusy(false)
    if (status === 200) { setMsg(`«${row.name}» siyahıya əlavə edildi`); void load() }
    else setErr('Əlavə edilmədi')
  }

  // Alphabetical (az) — an unsorted list of 20 titles reads as noise; sorted, it scans like a catalogue.
  const byName = (a: JobPosition, b: JobPosition) => a.name.localeCompare(b.name, 'az')
  const catalogue = rows.filter((r) => r.inCatalogue).sort(byName)
  const orphans = rows.filter((r) => !r.inCatalogue).sort(byName)

  return (
    <div>
      <div className="card card-pad" style={{ marginBottom: 16 }}>
        <div className="card-title">Yeni vəzifə</div>
        <div style={{ display: 'flex', gap: 8, marginTop: 8, maxWidth: 480 }}>
          <input
            className="inp"
            value={draft}
            placeholder="məs. Bağban"
            onChange={(e) => setDraft(e.target.value)}
            onKeyDown={(e) => { if (e.key === 'Enter') void add() }}
          />
          <button className="btn btn-primary" disabled={busy} onClick={() => void add()}>Əlavə et</button>
        </div>
        <div className="muted" style={{ fontSize: 12, marginTop: 8 }}>
          İşçi əlavə edərkən vəzifə bu siyahıdan seçilir. Ona görə eyni iş bir neçə cür yazıla bilmir.
        </div>
        {msg && <div className="fb fb-ok" style={{ marginTop: 12 }}><IconCheck /><span>{msg}</span></div>}
        {err && <div className="fb fb-err" style={{ marginTop: 12 }}><IconX /><span>{err}</span></div>}
      </div>

      {/* Titles people hold that the catalogue never had — a bulk import can create these. Left
          invisible they would look like the list was complete while employees sat outside it. */}
      {orphans.length > 0 && (
        <div className="card card-pad" style={{ marginBottom: 16 }}>
          <div className="card-title">Siyahıda olmayan vəzifələr</div>
          <div className="muted" style={{ fontSize: 12, marginBottom: 10 }}>
            Bu adlar işçilərdə var, amma siyahıda yoxdur. Ya siyahıya əlavə edin, ya da mövcud bir
            vəzifəyə birləşdirin.
          </div>
          <div style={{ overflowX: 'auto' }}>
            <table className="tbl">
              <tbody>
                {orphans.map((row) => (
                  <tr key={row.name}>
                    <td style={{ fontWeight: 700 }}>{row.name}</td>
                    <td style={{ width: 90 }} className="muted">{row.count} işçi</td>
                    <td style={{ width: 320, textAlign: 'right' }}>
                      {mergeFrom === row.name ? (
                        <MergeControls
                          options={catalogue.map((c) => c.name)}
                          value={mergeInto}
                          onChange={setMergeInto}
                          onCancel={() => reset()}
                          onConfirm={() => void doMerge(row)}
                          busy={busy}
                        />
                      ) : (
                        <div style={{ display: 'flex', gap: 6, justifyContent: 'flex-end' }}>
                          <button className="btn btn-sm" disabled={busy} onClick={() => void adopt(row)}>
                            Siyahıya əlavə et
                          </button>
                          <button className="btn btn-sm" disabled={busy}
                            onClick={() => { setMergeFrom(row.name); setMergeInto('') }}>
                            Birləşdir
                          </button>
                        </div>
                      )}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </div>
      )}

      <div className="card card-pad">
        <div className="card-title" style={{ display: 'flex', alignItems: 'center', gap: 10 }}>
          <span>Vəzifələr</span>
          <span style={{ fontSize: 12, fontWeight: 700, color: 'var(--c600)', background: 'var(--c100)', borderRadius: 999, padding: '2px 10px' }}>
            {catalogue.length}
          </span>
        </div>
        {listStatus !== null && catalogue.length === 0 && (
          <div className="muted" style={{ marginTop: 8 }}>
            {listStatus === 200 ? 'Hələ vəzifə əlavə edilməyib.' : listFailureText(listStatus)}
          </div>
        )}
        {/* A responsive grid of compact rows, not one long bare table — 20 titles read as a catalogue
            this way. The name itself is the rename affordance (click it), so each row carries only the
            two genuinely destructive actions instead of three text buttons. */}
        <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fill, minmax(300px, 1fr))', gap: 8, marginTop: 12 }}>
          {catalogue.map((row) => (
            <div
              key={row.id}
              style={{
                display: 'flex', alignItems: 'center', gap: 10, minHeight: 54,
                padding: '8px 12px', border: '1px solid var(--c100)', borderRadius: 12, background: 'var(--white)',
              }}
            >
              {editing === row.id ? (
                <>
                  <input
                    className="inp"
                    autoFocus
                    value={editName}
                    onChange={(e) => setEditName(e.target.value)}
                    onKeyDown={(e) => {
                      if (e.key === 'Enter') void saveRename(row)
                      if (e.key === 'Escape') reset()
                    }}
                    style={{ flex: 1, minWidth: 0 }}
                  />
                  <button className="btn btn-sm btn-primary" disabled={busy} onClick={() => void saveRename(row)}>Saxla</button>
                  <button className="btn btn-sm" onClick={() => reset()}>Ləğv</button>
                </>
              ) : mergeFrom === row.name ? (
                <div style={{ flex: 1, minWidth: 0 }}>
                  <div style={{ fontWeight: 700, color: 'var(--c900)', marginBottom: 6 }}>{row.name}</div>
                  <MergeControls
                    options={catalogue.filter((c) => c.name !== row.name).map((c) => c.name)}
                    value={mergeInto}
                    onChange={setMergeInto}
                    onCancel={() => reset()}
                    onConfirm={() => void doMerge(row)}
                    busy={busy}
                  />
                </div>
              ) : (
                <>
                  <button
                    type="button"
                    title="Adını dəyiş"
                    onClick={() => { setEditing(row.id); setEditName(row.name); setErr(null) }}
                    style={{ flex: 1, minWidth: 0, textAlign: 'left', background: 'none', border: 'none', cursor: 'pointer', padding: 0 }}
                  >
                    <div style={{ fontWeight: 700, color: 'var(--c900)', overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
                      {row.name}
                    </div>
                    <div className="muted" style={{ fontSize: 12 }}>{row.count} işçi</div>
                  </button>
                  {row.count > 0 && (
                    <button className="btn btn-sm" title="Başqa vəzifəyə birləşdir"
                      onClick={() => { setMergeFrom(row.name); setMergeInto(''); setErr(null) }}>
                      Birləşdir
                    </button>
                  )}
                  <button className="btn btn-sm btn-ghost-danger" title="Sil" aria-label="Sil" disabled={busy} onClick={() => void remove(row)}
                    style={{ padding: '6px 8px' }}>
                    <IconTrash />
                  </button>
                </>
              )}
            </div>
          ))}
        </div>
        <div className="muted" style={{ fontSize: 12, marginTop: 12 }}>
          Ada klikləyib dəyişəndə həmin vəzifədəki bütün işçilər yeni ada keçir. Mövcud bir adı
          yazsanız, iki vəzifə birləşir.
        </div>
      </div>
    </div>
  )
}

/** Pick the surviving title. A free-text box here would recreate the duplicate it is meant to fix. */
function MergeControls({
  options, value, onChange, onCancel, onConfirm, busy,
}: {
  options: string[]
  value: string
  onChange: (v: string) => void
  onCancel: () => void
  onConfirm: () => void
  busy: boolean
}) {
  return (
    <div style={{ display: 'flex', gap: 6, justifyContent: 'flex-end', alignItems: 'center' }}>
      <select className="inp" value={value} onChange={(e) => onChange(e.target.value)} style={{ maxWidth: 200 }}>
        <option value="">Hansına birləşsin?</option>
        {options.map((n) => <option key={n} value={n}>{n}</option>)}
      </select>
      <button className="btn btn-sm btn-primary" disabled={busy || !value} onClick={onConfirm}>Birləşdir</button>
      <button className="btn btn-sm" onClick={onCancel}>Ləğv</button>
    </div>
  )
}
