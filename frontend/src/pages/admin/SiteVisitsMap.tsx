import { useEffect, useMemo } from 'react'
import { Circle, CircleMarker, MapContainer, TileLayer, Tooltip, useMap } from 'react-leaflet'
import 'leaflet/dist/leaflet.css'
import type { SiteVisit } from '../../api/siteVisits'
import { basemap } from '../../lib/basemap'
import { fmtDateTime } from '../../lib/format'
import { STATUS_TEXT } from './siteVisitText'

const BASE = basemap()

/** The marker's colour repeats the status word in the tooltip and the legend — never the only carrier of it. */
const COLOUR: Record<SiteVisit['status'], { stroke: string; fill: string }> = {
  Verified: { stroke: '#15803d', fill: '#22c55e' },
  Approved: { stroke: '#15803d', fill: '#22c55e' },
  Pending: { stroke: '#0369a1', fill: '#0ea5e9' },
  NeedsReview: { stroke: '#b45309', fill: '#f59e0b' },
  Rejected: { stroke: '#b91c1c', fill: '#ef4444' },
}

function FitBounds({ visits }: { visits: SiteVisit[] }) {
  const map = useMap()
  const key = visits.map((v) => v.id).join('|')
  useEffect(() => {
    const coords = visits.map((v) => [v.latitude, v.longitude] as [number, number])
    if (coords.length === 0) return
    if (coords.length === 1) {
      map.setView(coords[0], 16)
      return
    }
    map.fitBounds(coords, { padding: [40, 40], maxZoom: 16 })
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key])
  return null
}

/**
 * The visits of the list, where they were made. One point per visit; a faint circle shows how sure the phone was of
 * the position when it was poor (over 100 m), so a point in the wrong street reads as «the phone was not sure», not as
 * «they were somewhere else».
 */
export function SiteVisitsMap({ visits, onPick }: { visits: SiteVisit[]; onPick?: (id: string) => void }) {
  const centre = useMemo<[number, number]>(
    () => (visits.length > 0 ? [visits[0].latitude, visits[0].longitude] : [40.4093, 49.8671]),
    [visits],
  )

  return (
    <div className="card" style={{ marginBottom: 14, overflow: 'hidden' }}>
      <div className="card-pad" style={{ paddingBottom: 8, display: 'flex', flexWrap: 'wrap', gap: 12, fontSize: 12 }}>
        {(['Verified', 'Pending', 'NeedsReview', 'Rejected'] as const).map((s) => (
          <span key={s} style={{ display: 'inline-flex', alignItems: 'center', gap: 6 }}>
            <span aria-hidden style={{ width: 10, height: 10, borderRadius: 999, background: COLOUR[s].fill, border: `1.5px solid ${COLOUR[s].stroke}` }} />
            {s === 'Verified' ? 'Təsdiqlənib' : STATUS_TEXT[s]}
          </span>
        ))}
      </div>
      <div className="lux-map" style={{ height: 420, width: '100%' }}>
        <MapContainer center={centre} zoom={13} scrollWheelZoom style={{ height: '100%', width: '100%' }}>
          <TileLayer url={BASE.url} attribution={BASE.attribution} subdomains={BASE.subdomains} maxZoom={BASE.maxZoom} />
          <FitBounds visits={visits} />
          {visits.map((v) => (
            <CircleMarker
              key={v.id}
              center={[v.latitude, v.longitude]}
              radius={7}
              pathOptions={{ color: COLOUR[v.status].stroke, fillColor: COLOUR[v.status].fill, fillOpacity: 0.9, weight: 1.5 }}
              eventHandlers={onPick ? { click: () => onPick(v.id) } : undefined}
            >
              <Tooltip>
                {v.employeeName} — {fmtDateTime(v.visitedAtUtc)} — {STATUS_TEXT[v.status]}
              </Tooltip>
            </CircleMarker>
          ))}
          {visits
            .filter((v) => v.lowAccuracy && v.accuracyMeters != null)
            .map((v) => (
              <Circle
                key={`acc-${v.id}`}
                center={[v.latitude, v.longitude]}
                radius={v.accuracyMeters!}
                pathOptions={{ color: COLOUR[v.status].stroke, fillOpacity: 0.05, weight: 1, dashArray: '4 4' }}
              />
            ))}
        </MapContainer>
      </div>
    </div>
  )
}
