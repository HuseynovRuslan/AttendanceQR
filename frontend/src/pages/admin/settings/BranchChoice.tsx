import { useState } from 'react'
import type { PreferenceBranch } from '../../../api/notificationCenter'
import { matchesSearch } from '../../../lib/searchFold'
import type { Draft } from '../../NotificationSettingsPage'

/** With fewer branches than this the list is read at a glance. */
const SEARCH_FROM = 8

interface Props {
  branches: PreferenceBranch[]
  isCompanyWide: boolean
  draft: Draft
  onChange: (part: Partial<Draft>) => void
}

/** From which branches the person hears: all they may see, or a pick from those. */
export function BranchChoice({ branches, isCompanyWide, draft: { branchMode, locationIds }, onChange }: Props) {
  const [search, setSearch] = useState('')
  const shown = branches.filter((branch) => matchesSearch(search, branch.name, branch.structureName))

  function toggle(id: string) {
    onChange({ locationIds: locationIds.includes(id) ? locationIds.filter((one) => one !== id) : [...locationIds, id] })
  }

  function addShown() {
    onChange({ locationIds: [...new Set([...locationIds, ...shown.map((branch) => branch.id)])] })
  }

  return (
    <>
      <h3 className="set-subtitle">Bildiriş alınacaq filiallar</h3>
      <div className="seg set-seg" role="group" aria-label="Bildiriş alınacaq filiallar">
        <button type="button" className="seg-btn" aria-pressed={branchMode === 'all'} onClick={() => onChange({ branchMode: 'all' })}>Hamısı</button>
        <button type="button" className="seg-btn" aria-pressed={branchMode === 'selected'} onClick={() => onChange({ branchMode: 'selected' })}>Seçilənlər</button>
      </div>
      {branchMode === 'all' && (
        <p className="set-hint">{isCompanyWide ? 'Şirkətin bütün filialları, sonradan açılanlar da.' : `Rəhbərlik etdiyiniz ${branches.length} filial.`}</p>
      )}
      {branchMode === 'selected' && (
        <div className="set-branches">
          {branches.length >= SEARCH_FROM && (
            <input className="inp" type="search" value={search} onChange={(event) => setSearch(event.target.value)} placeholder="Filial axtar" aria-label="Filial axtar" />
          )}
          <div className="set-buttons">
            <span className="set-hint set-count" aria-live="polite">{locationIds.length} / {branches.length} seçilib</span>
            <button type="button" className="btn btn-sm" onClick={addShown}>{search.trim() ? 'Tapılanları seç' : 'Hamısını seç'}</button>
            <button type="button" className="btn btn-sm" disabled={locationIds.length === 0} onClick={() => onChange({ locationIds: [] })}>Təmizlə</button>
          </div>
          <div className="set-branch-list">
            {shown.map((branch) => (
              <label key={branch.id} className="set-branch">
                <input type="checkbox" checked={locationIds.includes(branch.id)} onChange={() => toggle(branch.id)} />
                <span>{branch.name}</span>
                {branch.structureName && <span className="set-hint">{branch.structureName}</span>}
              </label>
            ))}
            {shown.length === 0 && <p className="set-hint">Belə filial tapılmadı.</p>}
          </div>
        </div>
      )}
    </>
  )
}
