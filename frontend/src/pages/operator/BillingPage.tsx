import { useEffect, useMemo, useState } from 'react'
import {
  NON_PAYING_PLAN, downloadBillingReport, getBilling, markBilling, setBillingPackage, type BillingPackage, type BillingResponse, type BillingRow,
} from '../../api/admin'
import { ConsoleToolbar, EmptyState, TableSkeleton, TenantAvatar, matches, useTableSort } from './console'
import { parseMoney, formatMoney as money, moneyInputFilter, MONEY_MAX } from '../../lib/money'
import { limitErrorText } from '../../lib/limitErrors'
import { useCan } from './OperatorContext'
import { Icon } from './ui'

const MONTHS_AZ = [
  'Yanvar', 'Fevral', 'Mart', 'Aprel', 'May', 'İyun',
  'İyul', 'Avqust', 'Sentyabr', 'Oktyabr', 'Noyabr', 'Dekabr',
]

/** The picker's value for «Fərdi qiymət» — not a package name, so it can never collide with one. */
const FIXED = '__fixed'

/** «Start — 4 ₼/işçi», «Xüsusi — 0.99 ₼/işçi, filial pulsuz». */
function packageLabel(p: BillingPackage) {
  if (p.nonPaying) return 'Hələ ödəniş etmir — cəmə daxil deyil'
  return `${p.name} — ${p.ratePerEmployee} ₼/işçi${p.locationFee === 0 ? ', filial pulsuz' : ''}`
}

function Stat({ label, value, tone }: { label: string; value: string; tone?: 'ok' | 'warn' }) {
  const color = tone === 'ok' ? 'var(--leaf-d)' : tone === 'warn' ? 'var(--clay)' : 'var(--c900)'
  return (
    <div className="card card-pad" style={{ flex: 1, minWidth: 150 }}>
      <div className="muted" style={{ fontSize: 12, marginBottom: 4 }}>{label}</div>
      <div style={{ fontSize: 22, fontWeight: 800, color, fontVariantNumeric: 'tabular-nums' }}>{value}</div>
    </div>
  )
}

export function BillingPage() {
  const now = new Date()
  const [year, setYear] = useState(now.getUTCFullYear())
  const [month, setMonth] = useState(now.getUTCMonth() + 1)
  const [data, setData] = useState<BillingResponse | null>(null)
  const [loading, setLoading] = useState(true)
  const [busyId, setBusyId] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  // The «Fərdi qiymət» amount being typed for one company — typed in its row, saved with «Saxla».
  const [fixedEdit, setFixedEdit] = useState<{ id: string; value: string } | null>(null)
  const canBill = useCan('Billing')
  const [exporting, setExporting] = useState<'pdf' | 'xlsx' | null>(null)
  const [query, setQuery] = useState('')
  const [only, setOnly] = useState('all')
  // Biggest invoice first: the money is what this page is read for.
  const { sort, Th, key: sortKey, dir: sortDir } = useTableSort<BillingRow>('amount', 'desc')

  async function load() {
    setLoading(true)
    try {
      const res = await getBilling(year, month)
      if (res.status === 200 && res.data && 'rows' in res.data) {
        setData(res.data)
        setError(null)
      } else if (res.status === 403) {
        setError('İcazəniz yoxdur')
      } else {
        setError('Yüklənmədi')
      }
    } catch {
      setError('Yüklənmədi')
    } finally {
      setLoading(false)
    }
  }

  useEffect(() => {
    void load()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [year, month])

  function shift(delta: number) {
    let m = month + delta
    let y = year
    if (m < 1) { m = 12; y -= 1 } else if (m > 12) { m = 1; y += 1 }
    setMonth(m)
    setYear(y)
  }

  async function toggle(r: BillingRow) {
    if (!r.isPaid) {
      const input = window.prompt(
        `«${r.displayName}» — ${MONTHS_AZ[month - 1]} ${year} üçün ödənilən məbləğ (₼):`,
        String(r.amount),
      )
      if (input === null) return
      // parseMoney rejects empty (would otherwise be 0 → "paid for 0 ₼"), NaN and ambiguous "1.250".
      const amt = parseMoney(input)
      if (amt === null) { setError(`Məbləğ yanlışdır — məs. 1250 və ya 1250.50 (ən çox ${money(MONEY_MAX)})`); return }
      setBusyId(r.tenantId); setError(null)
      const { status, data } = await markBilling(r.tenantId, { year, month, isPaid: true, amount: amt })
      setBusyId(null)
      if (status === 200) await load(); else setError(limitErrorText(data, { amount: 'Məbləğ' }) ?? 'Alınmadı')
    } else {
      if (!window.confirm(`«${r.displayName}» — ödəniş qeydini geri alaq?`)) return
      setBusyId(r.tenantId); setError(null)
      const { status } = await markBilling(r.tenantId, { year, month, isPaid: false })
      setBusyId(null)
      if (status === 200) await load(); else setError('Alınmadı')
    }
  }

  // The package is the company's, not this month's: every month not yet marked is priced on it from now on, so
  // the choice is said out loud before it is made. A month already marked keeps the amount it was marked with.
  // «Fərdi qiymət» is typed by hand in the row; any other choice is calculated, so it removes a fixed price.
  async function choosePackage(r: BillingRow, value: string) {
    if (value === FIXED) {
      setError(null)
      // A company that does not pay yet has no amount to start from — «0» would be saved as its price.
      setFixedEdit({ id: r.tenantId, value: r.exempt ? '' : String(r.priceOverride ?? r.liveAmount) })
      return
    }
    setFixedEdit(null)
    const next = data?.packages.find((p) => p.name === value)
    const what = next ? `«${packageLabel(next)}»` : `avtomatik (işçi sayına görə — indi ${r.autoPackage})`
    const dropsFixed = r.priceOverride != null
      ? `\n\nFərdi qiymət (${money(r.priceOverride)}) silinəcək${next?.nonPaying ? '' : ' — məbləğ paketə görə hesablanacaq'}.`
      : ''
    const totals = next?.nonPaying
      ? '\n\nSiyahıda qalacaq, amma məbləği «Gözlənilən» və «Gözləyir» cəmlərinə düşməyəcək.'
      : ''
    // Only a paid month stands whatever is chosen; an unpaid one leaves the totals with «Hələ ödəniş etmir».
    const settled = r.settled && !r.exempt && (r.isPaid || !next?.nonPaying)
      ? `\n\n${MONTHS_AZ[month - 1]} artıq qeyd olunub (${money(r.amount)}) — o dəyişmir, yeni qiymət növbəti aydan.`
      : ''
    if (!window.confirm(`«${r.displayName}» üçün paket: ${what}.${totals}${dropsFixed}${settled}`)) return
    setBusyId(r.tenantId); setError(null)
    const { status } = await setBillingPackage(r.tenantId, { plan: value || null })
    setBusyId(null)
    if (status === 200) await load(); else setError('Paket dəyişmədi')
  }

  async function saveFixed(r: BillingRow) {
    if (!fixedEdit) return
    // parseMoney refuses empty, NaN and an ambiguous "1.250" — a fixed price is never guessed.
    const amt = parseMoney(fixedEdit.value)
    if (amt === null) { setError(`Fərdi qiymət yanlışdır — məs. 300 və ya 300.50 (ən çox ${money(MONEY_MAX)})`); return }
    setBusyId(r.tenantId); setError(null)
    const { status, data: res } = await setBillingPackage(r.tenantId, { fixedPrice: amt })
    setBusyId(null)
    if (status === 200) { setFixedEdit(null); await load() }
    else setError(limitErrorText(res, { monthlyPriceOverride: 'Fərdi qiymət' }) ?? 'Fərdi qiymət saxlanmadı')
  }

  const t = data?.totals

  const shown = useMemo(() => {
    const rows = (data?.rows ?? []).filter(
      (r) => only === 'all'
        || (only === 'paid' ? r.isPaid : only === 'exempt' ? r.exempt : !r.isPaid && !r.exempt),
    )
    return sort(rows.filter((r) => matches(query, r.displayName)))
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [data, query, only, sortKey, sortDir])

  // One press, no questions: the month on the screen. When the list is narrowed (a search, «Gözləyir»), the file is
  // the same narrowed list — and says so in its own second line. «Hesabatı çıxar» is the page for management (PDF);
  // «Excel» is the same rows to count on with.
  const narrowed = only !== 'all' || query.trim() !== ''
  async function exportMonth(format: 'pdf' | 'xlsx') {
    setExporting(format); setError(null)
    try {
      const ok = await downloadBillingReport(format, year, month, narrowed ? shown.map((r) => r.tenantId) : undefined)
      if (!ok) setError('Hesabat hazırlanmadı')
    } catch {
      setError('Hesabat hazırlanmadı — internet bağlantısını yoxlayın')
    } finally {
      setExporting(null)
    }
  }

  const exportWhat = narrowed
    ? 'Siyahıda görünən şirkətlərin hesabatını'
    : `${MONTHS_AZ[month - 1]} ${year} hesabatını`

  const FILTERS = [
    { key: 'all', label: 'Hamısı', count: data?.rows.length ?? 0 },
    { key: 'unpaid', label: 'Gözləyir', count: (t?.totalCount ?? 0) - (t?.paidCount ?? 0) },
    { key: 'paid', label: 'Ödənilib', count: t?.paidCount ?? 0 },
    // Only while there is such a company (or its list is the one open).
    ...(t?.exemptCount || only === 'exempt'
      ? [{ key: 'exempt', label: 'Ödəniş etmir', count: t?.exemptCount ?? 0 }]
      : []),
  ]

  return (
    <div>
      {/* Month selector */}
      <div style={{ display: 'flex', alignItems: 'center', gap: 10, marginBottom: 16 }}>
        <button className="btn btn-sm" onClick={() => shift(-1)} aria-label="Əvvəlki ay">←</button>
        <div style={{ fontWeight: 800, fontSize: 16, minWidth: 150, textAlign: 'center' }}>
          {MONTHS_AZ[month - 1]} {year}
        </div>
        <button className="btn btn-sm" onClick={() => shift(1)} aria-label="Sonrakı ay">→</button>
      </div>

      {error && <div className="fb fb-err" style={{ marginBottom: 14 }}>{error}</div>}

      {/* Totals */}
      <div style={{ display: 'flex', gap: 12, marginBottom: 18, flexWrap: 'wrap' }}>
        <Stat label="Gözlənilən (MRR)" value={money(t?.billed ?? 0)} />
        <Stat label="Yığılıb" value={money(t?.collected ?? 0)} tone="ok" />
        <Stat label="Gözləyir" value={money(t?.outstanding ?? 0)} tone={t && t.outstanding > 0 ? 'warn' : undefined} />
        <Stat label="Ödəniş" value={`${t?.paidCount ?? 0} / ${t?.totalCount ?? 0}`} />
      </div>

      <div className="card">
        <ConsoleToolbar
          query={query}
          onQuery={setQuery}
          placeholder="Şirkət adı üzrə axtar…"
          filters={FILTERS}
          activeFilter={only}
          onFilter={setOnly}
        >
          <button
            type="button"
            className="opx-btn icon-left"
            disabled={exporting !== null || loading || shown.length === 0}
            onClick={() => void exportMonth('pdf')}
            title={`${exportWhat} PDF kimi yüklə`}
          >
            <Icon name="download" />
            {exporting === 'pdf' ? 'Hazırlanır…' : 'Hesabatı çıxar'}
          </button>
          <button
            type="button"
            className="opx-btn"
            disabled={exporting !== null || loading || shown.length === 0}
            onClick={() => void exportMonth('xlsx')}
            title={`${exportWhat} Excel faylı kimi yüklə`}
          >
            {exporting === 'xlsx' ? 'Hazırlanır…' : 'Excel'}
          </button>
        </ConsoleToolbar>
        <table className="tbl">
          <thead>
            <tr>
              <Th field="displayName">Şirkət</Th>
              <th>Paket</th>
              <Th field="employeeCount" className="num">İşçi</Th>
              <Th field="amount" className="num">Aylıq məbləğ</Th>
              <th>Status</th>
              <th />
            </tr>
          </thead>
          <tbody>
            {loading && <TableSkeleton rows={5} cols={6} />}
            {!loading && shown.length === 0 && (
              <tr><td colSpan={6} style={{ padding: 0 }}>
                <EmptyState
                  icon={data && data.rows.length > 0 ? '🔍' : '💳'}
                  title={data && data.rows.length > 0 ? 'Nəticə yoxdur' : 'Bu ay üçün faktura yoxdur'}
                  note={data && data.rows.length > 0
                    ? 'Axtarışı və ya süzgəci dəyişin.'
                    : 'Aktiv şirkət olan kimi aylıq məbləğlər burada hesablanacaq.'}
                />
              </td></tr>
            )}
            {!loading && shown.map((r) => (
              <tr key={r.tenantId}>
                <td>
                  <div className="con-named">
                    <TenantAvatar name={r.displayName} />
                    <div className="con-named-t">
                      <b>
                        {r.displayName}
                        {!r.isActive && (
                          <span className="tag" style={{ marginLeft: 6, background: 'var(--tag-neutral, rgba(0,0,0,0.05))', color: 'var(--c400)' }}>
                            deaktiv
                          </span>
                        )}
                      </b>
                    </div>
                  </div>
                </td>
                <td>
                  {canBill && r.isActive ? (
                    <>
                      <select
                        className="inp"
                        style={{ maxWidth: 290 }}
                        aria-label={`«${r.displayName}» — paket`}
                        value={fixedEdit?.id === r.tenantId || r.priceOverride != null ? FIXED : (r.plan ?? '')}
                        disabled={busyId === r.tenantId}
                        onChange={(e) => void choosePackage(r, e.target.value)}
                      >
                        <option value="">Avtomatik ({r.autoPackage})</option>
                        {(data?.packages ?? []).map((p) => <option key={p.name} value={p.name}>{packageLabel(p)}</option>)}
                        <option value={FIXED}>
                          {r.priceOverride != null ? `Fərdi qiymət — ${money(r.priceOverride)}` : 'Fərdi qiymət (əllə yazılır)'}
                        </option>
                      </select>
                      {fixedEdit?.id === r.tenantId ? (
                        <div style={{ display: 'flex', gap: 6, alignItems: 'center', marginTop: 6 }}>
                          <input
                            className="inp"
                            style={{ width: 110 }}
                            inputMode="decimal"
                            autoFocus
                            aria-label={`«${r.displayName}» — fərdi aylıq qiymət (₼)`}
                            placeholder="məs. 300"
                            value={fixedEdit.value}
                            onChange={(e) => setFixedEdit({ id: r.tenantId, value: moneyInputFilter(e.target.value) })}
                            onKeyDown={(e) => {
                              if (e.key === 'Enter') void saveFixed(r)
                              if (e.key === 'Escape') setFixedEdit(null)
                            }}
                          />
                          <span className="muted" style={{ fontSize: 12 }}>₼ / ay</span>
                          <button className="btn btn-sm btn-primary" disabled={busyId === r.tenantId} onClick={() => void saveFixed(r)}>
                            Saxla
                          </button>
                          <button className="btn btn-sm" onClick={() => setFixedEdit(null)}>Ləğv</button>
                        </div>
                      ) : r.priceOverride != null && (
                        <button
                          className="btn btn-sm"
                          style={{ marginTop: 6 }}
                          onClick={() => setFixedEdit({ id: r.tenantId, value: String(r.priceOverride) })}
                        >
                          Məbləği dəyiş
                        </button>
                      )}
                    </>
                  ) : (
                    <span style={{ fontWeight: 600 }}>
                      {r.priceOverride != null ? `Fərdi qiymət — ${money(r.priceOverride)}` : r.plan ?? `Avtomatik (${r.autoPackage})`}
                    </span>
                  )}
                </td>
                <td className="num" style={{ fontVariantNumeric: 'tabular-nums' }}>{r.employeeCount}</td>
                <td className="num" style={{ fontVariantNumeric: 'tabular-nums' }}>
                  <div style={{ fontWeight: 700 }}>{r.exempt ? '—' : money(r.amount)}</div>
                  {r.exempt && (
                    <div className="muted" style={{ fontSize: 11, fontWeight: 400, whiteSpace: 'nowrap' }}>cəmə daxil deyil</div>
                  )}
                  {/* Why this amount: only for a month still priced live on the package. A marked month shows the
                      amount it was marked with, and a negotiated price is not a per-employee sum. */}
                  {!r.settled && !r.exempt && r.priceOverride == null && r.employeeCount > 0 && (
                    <div className="muted" style={{ fontSize: 11, fontWeight: 400, whiteSpace: 'nowrap' }}>
                      {r.employeeCount} × {r.ratePerEmployee} ₼
                      {r.locationFee > 0 && r.locationCount > 0 && <> + {r.locationCount} filial × {r.locationFee} ₼</>}
                    </div>
                  )}
                  {!r.settled && r.priceOverride != null && (
                    <div className="muted" style={{ fontSize: 11, fontWeight: 400 }}>fərdi qiymət</div>
                  )}
                  {/* A marked month keeps its amount; when the package or price has changed since, say what the
                      next month will cost so the change does not look like it did nothing. */}
                  {r.settled && !r.exempt && r.liveAmount !== r.amount && (
                    <div style={{ fontSize: 11, fontWeight: 600, color: 'var(--c400)', whiteSpace: 'nowrap' }}>
                      növbəti aydan: {r.plan === NON_PAYING_PLAN && r.priceOverride == null ? 'ödəniş etmir' : money(r.liveAmount)}
                    </div>
                  )}
                </td>
                <td>
                  {r.exempt ? (
                    <span className="tag" style={{ background: 'var(--amber-bg)', color: 'var(--amber-fg)', whiteSpace: 'nowrap' }}>
                      Ödəniş etmir
                    </span>
                  ) : r.isPaid ? (
                    <span className="tag" style={{ background: 'var(--leaf-bg)', color: 'var(--leaf-d)' }}>
                      ✓ Ödənilib
                    </span>
                  ) : (
                    <span className="tag" style={{ background: 'var(--tag-neutral, rgba(0,0,0,0.05))', color: 'var(--c400)' }}>
                      Gözləyir
                    </span>
                  )}
                </td>
                <td style={{ textAlign: 'right', whiteSpace: 'nowrap' }}>
                  {/* Nothing to mark for a company that does not pay yet: the day it does, its package is chosen first. */}
                  {canBill && !r.exempt && (
                    <button
                      className={`btn btn-sm${r.isPaid ? '' : ' btn-primary'}`}
                      disabled={busyId === r.tenantId}
                      onClick={() => void toggle(r)}
                    >
                      {busyId === r.tenantId ? '…' : r.isPaid ? 'Geri al' : 'Ödənildi'}
                    </button>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>

      <div className="muted" style={{ fontSize: 12, marginTop: 10 }}>
        Məbləğ: «Fərdi qiymət» seçilibsə, əllə yazılan məbləğ; əks halda seçilmiş paketin tarifi × işçi sayı + hər
        aktiv filial 5₼/ay («Xüsusi» paketdə filial pulsuzdur). «Avtomatik»də paketi işçi sayı seçir: 1–10 → Start 4₼,
        11–50 → Biznes 3.5₼, 51+ → 3₼. Paket seçəndə fərdi qiymət silinir. Artıq «Ödənildi» qeyd olunmuş ay dəyişmir —
        yeni qiymət növbəti aydan. «Hələ ödəniş etmir» seçilən şirkət siyahıda qalır, amma heç bir cəmə düşmür. «Ödənildi» qeyd edərkən məbləği dəyişə bilərsiniz.
      </div>
    </div>
  )
}
