import { useEffect, useState } from 'react'
import { EmployeeLink } from '../../components/EmployeeLink'
import { getVoteResults, type VoteResults } from '../../api/vote'
import { asAnswer } from '../../lib/asAnswer'
import { listFailureText } from '../../lib/listFailure'
import { VoteCampaignCard } from './VoteCampaignCard'

const MONTHS = [
  'Yanvar', 'Fevral', 'Mart', 'Aprel', 'May', 'İyun',
  'İyul', 'Avqust', 'Sentyabr', 'Oktyabr', 'Noyabr', 'Dekabr',
]

function periodOf(offsetMonths: number): string {
  const d = new Date()
  d.setDate(1)
  d.setMonth(d.getMonth() + offsetMonths)
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-01`
}

/** Branch-by-branch ballot results. Admins see them live (they have to chase turnout); employees
 *  never do until the month closes. */
export function VoteResultsPage() {
  const [offset, setOffset] = useState(0)
  const [data, setData] = useState<VoteResults | null>(null)
  const [loaded, setLoaded] = useState(false)
  /** The results did not come: with what status. */
  const [failed, setFailed] = useState<number | null>(null)
  // Bumped when the campaign card changes something, so the results below reload with it.
  const [reloadKey, setReloadKey] = useState(0)
  // Results belong to a ballot. With no campaign for the month there is nothing to show — any
  // tallies left behind by a deleted one are not a result.
  const [hasCampaign, setHasCampaign] = useState(true)

  const period = periodOf(offset)

  useEffect(() => {
    // False once another month was chosen: a slow answer for the old one must not stand under the new name.
    let isCurrent = true
    setLoaded(false)
    void asAnswer(getVoteResults(period)).then(({ status, data }) => {
      if (!isCurrent) return
      setData(status === 200 && data && 'branches' in data ? data : null)
      setFailed(status === 200 ? null : status)
      setLoaded(true)
    })
    return () => { isCurrent = false }
  }, [period, reloadKey])

  const d = new Date()
  d.setDate(1)
  d.setMonth(d.getMonth() + offset)
  const label = `${MONTHS[d.getMonth()]} ${d.getFullYear()}`
  const winnerFor = (locationId: string) => data?.winners?.find((w) => w.locationId === locationId)

  return (
    <div>
      <div className="chip-row">
        <button type="button" className={`chip${offset === 0 ? ' active' : ''}`} aria-pressed={offset === 0} onClick={() => setOffset(0)}>Bu ay</button>
        <button type="button" className={`chip${offset === -1 ? ' active' : ''}`} aria-pressed={offset === -1} onClick={() => setOffset(-1)}>Keçən ay</button>
        <button type="button" className={`chip${offset === -2 ? ' active' : ''}`} aria-pressed={offset === -2} onClick={() => setOffset(-2)}>2 ay əvvəl</button>
      </div>

      <VoteCampaignCard
        period={period}
        label={label}
        onChanged={() => setReloadKey((k) => k + 1)}
        onCampaign={setHasCampaign}
      />

      {hasCampaign && loaded && (!data || data.branches.length === 0) && (
        <div className="card panel-empty">
          {failed != null ? listFailureText(failed) : 'Hələ səs verilməyib.'}
        </div>
      )}

      <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(320px, 1fr))', gap: 16 }}>
        {hasCampaign && data?.branches.map((b) => {
          const winner = winnerFor(b.locationId)
          const total = b.results.reduce((s, r) => s + r.votes, 0) || 1
          return (
            <div className="card card-pad" key={b.locationId}>
              <div className="card-title">{b.locationName}</div>
              <div style={{ display: 'flex', flexDirection: 'column', gap: 12 }}>
                {b.results.map((r, i) => {
                  const isWinner = winner ? winner.employeeId === r.employeeId : i === 0 && !data.open
                  const pct = Math.round((r.votes / total) * 100)
                  return (
                    <div key={r.employeeId}>
                      <div style={{ display: 'flex', alignItems: 'baseline', justifyContent: 'space-between', marginBottom: 5 }}>
                        <div style={{ fontWeight: 700, fontSize: 13, color: 'var(--c900)' }}>
                          {isWinner && '🏆 '}
                          <EmployeeLink id={r.employeeId} name={r.fullName} />
                        </div>
                        <div style={{ fontSize: 13, fontWeight: 800, color: isWinner ? 'var(--leaf-d)' : 'var(--c600)' }}>
                          {r.votes} səs
                        </div>
                      </div>
                      <div className="dash-bar">
                        <i style={{ width: `${pct}%`, background: isWinner ? 'var(--leaf)' : 'var(--c300)' }} />
                      </div>
                    </div>
                  )
                })}
              </div>
            </div>
          )
        })}
      </div>
    </div>
  )
}
