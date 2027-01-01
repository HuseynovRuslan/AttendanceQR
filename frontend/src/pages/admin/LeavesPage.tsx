import { useEffect, useState } from 'react'
import { LeaveForm } from '../../components/LeaveForm'
import { EmployeeLink } from '../../components/EmployeeLink'
import { addLeave, deleteLeave, getLeaves, type LeaveRecord, type LeaveType } from '../../api/leaves'
import { getEmployeeSelection, type EmployeeSelectionRow } from '../../api/admin'
import { useHolds, useScopedRole } from '../../auth/AccessContext'
import {
  createManagerLeave, deleteManagerLeave, getLeaveSubjects, getManagerLeaves,
} from '../../api/manager'
import { IconTrash, IconX } from '../../components/icons'
import { asAnswer } from '../../lib/asAnswer'
import { fmtDate } from '../../lib/format'
import { listFailureText } from '../../lib/listFailure'

const TYPE_LABELS: Record<LeaveType, string> = {
  Vacation: 'Məzuniyyət',
  Sick: 'Xəstəlik',
  Unpaid: 'Ödənişsiz',
  Permission: 'İcazə',
  Rest: 'İstirahət',
  BusinessTrip: 'Ezamiyyət',
}

export function LeavesPage() {
  // The register's shape by «leaves.view»; in Enforced the narrowed one for anybody but the Company
  // administrator (see useScopedRole). Writing it is «leaves.manage» — an observer reads it only.
  const role = useScopedRole('leaves.view')
  const isManager = role === 'Manager'
  const mayManage = useHolds('leaves.manage', true)
  const [rows, setRows] = useState<LeaveRecord[]>([])
  const [employees, setEmployees] = useState<EmployeeSelectionRow[]>([])
  const [filterType, setFilterType] = useState<LeaveType | ''>('')
  const [error, setError] = useState<string | null>(null)
  const [saving, setSaving] = useState(false)
  const [deletingId, setDeletingId] = useState<string | null>(null)
  /** The register's own request failed: its empty row must not read «Qeyd yoxdur» — this register
   *  decides whether a day counts as unexcused absence. */
  const [listFailed, setListFailed] = useState<number | null>(null)
  /** The first answer has not come yet: «Qeyd yoxdur» would be a guess. */
  const [loading, setLoading] = useState(true)

  async function refresh() {
    // A manager reads the same register through their own endpoints, which return only their
    // branches' people and only plain staff. The admin ones are not merely wider — the roster carries
    // salary — so this is a branch, never a fetch-then-filter.
    const [leavesRes, empsRes] = isManager
      // leave-subjects, NOT the roster: a manager may file leave for a colleague at their own
      // branch — another manager, the admin who clocks in there — and the roster deliberately
      // returns plain staff only. Using it here is why «menecer digər menecerə icazə yaza bilmir»
      // was reported: the endpoint allowed it, the picker never listed them.
      ? await Promise.all([asAnswer(getManagerLeaves()), asAnswer(getLeaveSubjects())])
      : await Promise.all([asAnswer(getLeaves()), asAnswer(getEmployeeSelection())])
    // The manager rows are the same shape minus what a manager must not see — no salary on the
    // person, no cross-branch record — which is the point, so the cast goes through `unknown` rather
    // than pretending the two types overlap. Every field this screen reads is on both.
    if (leavesRes.status === 200 && Array.isArray(leavesRes.data))
      setRows(leavesRes.data as unknown as LeaveRecord[])
    setListFailed(leavesRes.status === 200 ? null : leavesRes.status)
    setLoading(false)
    if (empsRes.status === 200 && Array.isArray(empsRes.data))
      setEmployees(empsRes.data as unknown as EmployeeSelectionRow[])
  }

  useEffect(() => {
    void refresh()
  }, [])

  async function onDelete(l: LeaveRecord) {
    if (!window.confirm(`${l.employeeName} — ${TYPE_LABELS[l.type]} (${fmtDate(l.fromDate)}–${fmtDate(l.toDate)}) silinsin?`)) return
    setError(null)
    setDeletingId(l.id)
    const { status } = await asAnswer(isManager ? deleteManagerLeave(l.id) : deleteLeave(l.id))
    setDeletingId(null)
    if (status === 200) await refresh()
    else setError('Silinmədi')
  }

  const visible = filterType ? rows.filter((r) => r.type === filterType) : rows

  return (
    <div>
      <div className="fb" style={{ marginBottom: 16, background: 'var(--c50, #f6f8f4)', color: 'var(--c500)' }}>
        <span>
          Bu aralıqdakı günlərdə işçi <b>«Qayıb»</b> sayılmır. Maaşdan yalnız ödənişsiz məzuniyyət günləri çıxılır.
          Hər növ öz adı ilə görünür: <b>İstirahət</b> tabeldə <b>İs</b> (həftəlik istirahət isə H), <b>Məzuniyyət</b> M,{' '}
          <b>Xəstəlik</b> X, <b>Ödənişsiz</b> ÖM, <b>Ezamiyyət</b> Ez, <b>İcazə</b> İC. Həmin gündə
          giriş edilsə, gün yenə normal işlənmiş kimi sayılır.
        </span>
      </div>

      {error && (
        <div className="fb fb-err" style={{ marginBottom: 12 }}>
          <IconX />
          <span>{error}</span>
        </div>
      )}

      {/* One form for both surfaces — see LeaveForm for why the employee field is a list and why the
          defaults are what they are. The admin posts to the admin endpoint; the server re-checks. */}
      {mayManage && <LeaveForm
        // A leave subject carries no branch — a manager's list is one or two branches they already
        // know — so the second line shows the job instead, and says «həmkar» for a name that is not
        // ordinary staff, which is the one thing about that row worth flagging.
        people={employees.map((e) => ({
          id: e.id,
          fullName: e.fullName,
          locationName: isManager
            ? [(e as unknown as { position?: string | null }).position,
               (e as unknown as { isColleague?: boolean }).isColleague ? 'həmkar' : null]
                .filter(Boolean).join(' · ') || null
            : e.locationName,
        }))}
        busy={saving}
        onSubmit={async (input) => {
          setSaving(true)
          const body = {
            employeeIds: input.employeeIds,
            fromDate: input.fromDate,
            toDate: input.toDate,
            type: input.type as LeaveType,
            note: input.note,
          }
          const { status, data } = await asAnswer(isManager ? createManagerLeave(body) : addLeave(body))
          setSaving(false)
          await refresh()
          if (status === 200 && data && 'created' in data) return data
          // Everybody in the batch was already off over these dates: the server refuses the whole
          // thing but still names them, which is the part worth showing.
          if (data && 'skipped' in data && data.skipped) return { created: [], skipped: data.skipped }
          return null
        }}
      />}

      <div className="chip-row" style={{ marginBottom: 12 }}>
        <button type="button" className={`chip${!filterType ? ' active' : ''}`} aria-pressed={!filterType} onClick={() => setFilterType('')}>Hamısı</button>
        {(Object.keys(TYPE_LABELS) as LeaveType[]).map((t) => (
          <button key={t} type="button" className={`chip${filterType === t ? ' active' : ''}`} aria-pressed={filterType === t} onClick={() => setFilterType(t)}>
            {TYPE_LABELS[t]}
          </button>
        ))}
      </div>

      <div className="tbl-wrap tbl-cards">
        <table>
          <thead>
            <tr>
              <th>İşçi</th>
              <th>Növ</th>
              <th>Tarix aralığı</th>
              <th>Qeyd</th>
              <th style={{ textAlign: 'right' }}>Əməliyyat</th>
            </tr>
          </thead>
          <tbody>
            {visible.map((l) => (
              <tr key={l.id}>
                <td data-label="İşçi" style={{ fontWeight: 700, color: 'var(--c900)' }}><EmployeeLink id={l.employeeId} name={l.employeeName} /></td>
                <td data-label="Növ">{TYPE_LABELS[l.type]}</td>
                <td data-label="Tarix" className="mono">{fmtDate(l.fromDate)}–{fmtDate(l.toDate)}</td>
                <td data-label="Qeyd">{l.note ?? '—'}</td>
                <td data-label="">
                  {mayManage && (
                    <button className="btn btn-danger btn-sm" disabled={deletingId === l.id} onClick={() => onDelete(l)}>
                      <IconTrash /> Sil
                    </button>
                  )}
                </td>
              </tr>
            ))}
            {visible.length === 0 && (
              <tr>
                <td colSpan={5} className="muted" style={{ textAlign: 'center', padding: 28 }}>
                  {loading ? <span className="panel-wait">Yüklənir…</span> : listFailed != null ? listFailureText(listFailed) : 'Qeyd yoxdur'}
                </td>
              </tr>
            )}
          </tbody>
        </table>
      </div>
    </div>
  )
}

