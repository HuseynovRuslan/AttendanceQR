import { useEffect, useState } from 'react'
import { getScanTelemetry, type ScanTelemetryReport } from '../../api/admin'
import { fmtDate } from '../../lib/format'

/**
 * How scans go on the phones that make them — the numbers the audit of 03.12.2026 found nobody had (P1-5: no P50, P95
 * or P99 by phone model, no record of errors; the empty scan screen showed in nothing for a hundred days). Sent by the
 * phones after each scan, anonymous (owner's answer, 04.12.2026: «Bəli, adsız») and kept 90 days.
 */

const STEP: Record<string, string> = {
  today: 'Bugünkü vəziyyət',
  device: 'Cihaz cavabı',
  position: 'GPS',
  camera: 'Kamera hazır',
  poster: 'Poster tutulana qədər (insan)',
  preview: 'Oxundu → selfi görüntüsü',
  photo: 'Selfi',
  send: 'Göndərməyə qədər',
  answer: 'Server cavabı (xətlə)',
  card: 'Oxundu → nəticə',
}

const NO_PHOTO: Record<string, string> = {
  busy: 'kamera məşğul idi',
  denied: 'kamera icazəsi yoxdur',
  notfound: 'ön kamera yoxdur',
  noframe: 'kamera şəkil vermədi',
  timeout: 'kamera 8 s cavab vermədi',
  left: 'ekran bağlandı',
  unsupported: 'brauzer dəstəkləmir',
  error: 'naməlum xəta',
}

const ms = (v: number | null | undefined) => (v == null ? '—' : v >= 10_000 ? `${(v / 1000).toFixed(1)} s` : `${v} ms`)

export function ScanSpeedPanel() {
  const [days, setDays] = useState(7)
  const [data, setData] = useState<ScanTelemetryReport | null>(null)
  const [error, setError] = useState<string | null>(null)

  useEffect(() => {
    let alive = true
    setError(null)
    getScanTelemetry(days)
      .then((res) => {
        if (!alive) return
        if (res.status === 200 && res.data && 'scans' in res.data) setData(res.data)
        else setError(res.status === 403 ? 'İcazəniz yoxdur' : 'Yüklənmədi')
      })
      .catch(() => { if (alive) setError('Yüklənmədi') })
    return () => { alive = false }
  }, [days])

  return (
    <div className="card" style={{ marginTop: 18 }}>
      <div className="card-pad" style={{ display: 'flex', alignItems: 'baseline', gap: 12, flexWrap: 'wrap' }}>
        <h2 style={{ fontSize: 16, fontWeight: 800, margin: 0 }}>Real telefonlarda skan sürəti</h2>
        <span className="muted" style={{ fontSize: 12 }}>
          Adsızdır: işçi adı, koordinat və şəkil yoxdur · 90 gün saxlanır
        </span>
        <span style={{ marginLeft: 'auto', display: 'flex', gap: 6 }}>
          {[7, 30, 90].map((d) => (
            <button
              key={d}
              type="button"
              className={`btn btn-sm${d === days ? ' btn-primary' : ''}`}
              onClick={() => setDays(d)}
            >
              {d} gün
            </button>
          ))}
        </span>
      </div>

      {error && <div className="fb fb-err" style={{ margin: '0 16px 14px' }}>{error}</div>}
      {!error && !data && <div className="card-pad muted">Yüklənir…</div>}
      {data && data.scans === 0 && data.errors === 0 && (
        <div className="card-pad muted">Bu müddətdə telefonlardan hələ ölçmə gəlməyib.</div>
      )}

      {data && (data.scans > 0 || data.errors > 0) && (
        <div className="card-pad" style={{ display: 'grid', gap: 18 }}>
          <div style={{ display: 'flex', gap: 12, flexWrap: 'wrap' }}>
            <Fig label="Skan" value={String(data.scans)} />
            <Fig label="Oxundu → nəticə P50" value={ms(data.total.p50)} />
            <Fig label="P95" value={ms(data.total.p95)} />
            <Fig label="P99" value={ms(data.total.p99)} note={data.total.count < 100 ? 'az ölçmə — səs-küy' : undefined} />
            <Fig label="Server P95" value={ms(data.server.p95)} />
            <Fig label="Proqram xətası" value={String(data.errors)} warn={data.errors > 0} />
          </div>

          <Table
            title="Addımlar"
            head={['Addım', 'Say', 'P50', 'P95']}
            rows={data.steps.map((s) => [STEP[s.step] ?? s.step, String(s.count), ms(s.p50), ms(s.p95)])}
          />
          <Table
            title="Telefon modelinə görə (ən çox skan edənlər)"
            head={['Telefon', 'Skan', 'P50', 'P95', 'Şəkilsiz']}
            rows={data.byPhone.map((p) => [
              `${p.model}${p.os ? ` · ${p.os}` : ''}${p.platform === 'android-app' ? ' · tətbiq' : p.platform === 'ios-app' ? ' · iPhone tətbiqi' : ''}`,
              String(p.count), ms(p.p50), ms(p.p95), p.noPhoto > 0 ? String(p.noPhoto) : '—',
            ])}
          />
          <Table
            title="Şirkətə görə"
            head={['Şirkət', 'Skan', 'P50', 'P95', 'Server P95']}
            rows={data.byCompany.map((c) => [c.company, String(c.count), ms(c.p50), ms(c.p95), ms(c.serverP95)])}
          />
          <Table
            title="Versiyaya görə (ən yenilər)"
            head={['Build', 'İlk dəfə', 'Skan', 'P50', 'P95']}
            rows={data.byBuild.map((b) => [b.build, fmtDate(b.first.slice(0, 10)), String(b.count), ms(b.p50), ms(b.p95)])}
          />
          <div style={{ display: 'grid', gap: 18, gridTemplateColumns: 'repeat(auto-fit, minmax(260px, 1fr))' }}>
            <Table title="Nəticə" head={['Nəticə', 'Say']} rows={data.outcomes.map((o) => [o.outcome, String(o.count)])} />
            <Table
              title="Şəkilsiz girişin səbəbi"
              head={['Səbəb', 'Say']}
              rows={data.noPhoto.map((n) => [NO_PHOTO[n.reason] ?? n.reason, String(n.count)])}
              empty="Şəkilsiz giriş yoxdur"
            />
          </div>
          <Table
            title="Proqram xətaları"
            head={['Xəta', 'Say', 'Son dəfə', 'Ekran', 'Build']}
            rows={data.errorList.map((e) => [e.message, String(e.count), fmtDate(e.last.slice(0, 10)), e.path ?? '—', e.build ?? '—'])}
            empty="Xəta gəlməyib"
          />
        </div>
      )}
    </div>
  )
}

function Fig({ label, value, note, warn }: { label: string; value: string; note?: string; warn?: boolean }) {
  return (
    <div className="card card-pad" style={{ flex: 1, minWidth: 120 }}>
      <div className="muted" style={{ fontSize: 12, marginBottom: 4 }}>{label}</div>
      <div style={{ fontSize: 20, fontWeight: 800, fontVariantNumeric: 'tabular-nums', color: warn ? 'var(--clay)' : 'var(--c900)' }}>
        {value}
      </div>
      {note && <div className="muted" style={{ fontSize: 11, marginTop: 2 }}>{note}</div>}
    </div>
  )
}

function Table({ title, head, rows, empty }: { title: string; head: string[]; rows: string[][]; empty?: string }) {
  return (
    <div>
      <div style={{ fontSize: 13, fontWeight: 700, marginBottom: 6 }}>{title}</div>
      {rows.length === 0 ? (
        <div className="muted" style={{ fontSize: 13 }}>{empty ?? '—'}</div>
      ) : (
        <table className="tbl">
          <thead>
            <tr>{head.map((h, i) => <th key={h} className={i > 0 ? 'num' : undefined}>{h}</th>)}</tr>
          </thead>
          <tbody>
            {rows.map((r, i) => (
              <tr key={i}>
                {r.map((c, j) => (
                  <td key={j} className={j > 0 ? 'num' : undefined} style={j > 0 ? { fontVariantNumeric: 'tabular-nums' } : { wordBreak: 'break-word' }}>
                    {c}
                  </td>
                ))}
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </div>
  )
}
