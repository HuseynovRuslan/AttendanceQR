import { useEffect, useState } from 'react'
import { EmployeeLink } from '../../components/EmployeeLink'
import { getBirthdays, type BirthdayRow } from '../../api/admin'
import { asAnswer } from '../../lib/asAnswer'
import { listFailureText } from '../../lib/listFailure'

const MONTHS = [
  'Yanvar', 'Fevral', 'Mart', 'Aprel', 'May', 'İyun',
  'İyul', 'Avqust', 'Sentyabr', 'Oktyabr', 'Noyabr', 'Dekabr',
]

export function BirthdaysPage() {
  const [rows, setRows] = useState<BirthdayRow[]>([])
  const [loaded, setLoaded] = useState(false)
  const [failed, setFailed] = useState<number | null>(null)
  const monthName = MONTHS[new Date().getMonth()]
  const todayDay = new Date().getDate()

  useEffect(() => {
    void asAnswer(getBirthdays()).then(({ status, data }) => {
      if (status === 200 && Array.isArray(data)) setRows(data)
      else setFailed(status)
      setLoaded(true)
    })
  }, [])

  return (
    <div>
      <div className="card card-pad">
        <div className="card-title">🎂 {monthName} ayında doğum günü olanlar</div>

        {!loaded && <div className="panel-wait">Yüklənir…</div>}

        {loaded && failed != null && (
          <div className="muted" style={{ padding: '16px 0' }}>{listFailureText(failed)}</div>
        )}

        {loaded && failed == null && rows.length === 0 && (
          <div className="muted" style={{ padding: '16px 0' }}>
            Bu ay doğum günü olan yoxdur. (Yalnız tam doğum tarixi olan işçilər görünür — İşçilər
            səhifəsindən doğum tarixini əlavə edin.)
          </div>
        )}

        <div style={{ display: 'flex', flexDirection: 'column', gap: 8 }}>
          {rows.map((r) => {
            const upcoming = !r.isToday && r.day >= todayDay
            return (
              <div
                key={r.employeeId}
                style={{
                  display: 'flex',
                  alignItems: 'center',
                  gap: 12,
                  border: '1px solid var(--c100)',
                  borderRadius: 'var(--r)',
                  padding: '10px 14px',
                  background: r.isToday ? 'var(--leaf-bg)' : undefined,
                }}
              >
                <div
                  style={{
                    width: 44,
                    textAlign: 'center',
                    fontFamily: 'var(--app-font)',
                    fontWeight: 800,
                    fontSize: 20,
                    color: r.isToday ? 'var(--leaf-d)' : 'var(--c700)',
                    lineHeight: 1,
                  }}
                >
                  {r.day}
                  <div style={{ fontSize: 10, fontWeight: 600, color: 'var(--c400)' }}>{monthName.slice(0, 3)}</div>
                </div>
                <div style={{ flex: 1, minWidth: 0 }}>
                  <div style={{ fontWeight: 700, color: 'var(--c900)' }}>
                    <EmployeeLink id={r.employeeId} name={r.fullName} />
                  </div>
                  <div style={{ fontSize: 12, color: 'var(--c400)' }}>
                    {r.locationName}
                    {r.turningAge > 0 && ` · ${r.turningAge} yaş`}
                  </div>
                </div>
                {r.isToday ? (
                  <span className="tag" style={{ background: 'var(--leaf-bg)', color: 'var(--leaf-d)', fontWeight: 700 }}>
                    🎉 Bu gün!
                  </span>
                ) : upcoming ? (
                  <span className="tag" style={{ background: 'var(--amber-bg)', color: 'var(--warn-t)' }}>
                    yaxınlaşır
                  </span>
                ) : (
                  <span className="tag muted">keçib</span>
                )}
              </div>
            )
          })}
        </div>
      </div>
    </div>
  )
}
