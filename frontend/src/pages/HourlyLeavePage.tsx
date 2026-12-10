import { useCallback, useEffect, useRef, useState } from 'react'
import { SubPageHeader } from '../components/SubPageHeader'
import { cancelHourlyLeave, getMyHourlyLeaves, requestHourlyLeave, type HourlyLeave } from '../api/hourlyLeave'
import { COMPANY_FEATURE } from '../lib/companyFeatures'
import { useCompanyFeatureScreen } from '../lib/companyFeatureScreen'
import {
  companyToday, dateLabel, durationLabel, errorText, formProblem, minutesBetween, STATUS_LABEL,
} from '../lib/hourlyLeave'

function newRequestId(): string {
  return typeof crypto !== 'undefined' && 'randomUUID' in crypto
    ? crypto.randomUUID()
    : 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, (c) => {
      const r = (Math.random() * 16) | 0
      return (c === 'x' ? r : (r & 0x3) | 0x8).toString(16)
    })
}

const CHIP: Record<HourlyLeave['status'], string> = {
  Pending: 'bg-amber-50 text-amber-800 ring-amber-200',
  Approved: 'bg-emerald-50 text-emerald-800 ring-emerald-200',
  Rejected: 'bg-red-50 text-red-700 ring-red-200',
  Cancelled: 'bg-slate-100 text-slate-700 ring-slate-200',
  Revoked: 'bg-slate-100 text-slate-700 ring-slate-200',
}

/**
 * «Saatlıq icazə» — ask for a few hours off on a working day and see what was decided. Only for companies that have
 * the feature switched on (lib/companyFeatures); the server refuses it everywhere else.
 *
 * Built for an old phone on a weak line: one short form, native date/time pickers, the duration worked out as you
 * pick, and a submit that is safe to repeat — the same request id is sent until the server has answered, so a retry
 * after a dropped connection can never file two requests.
 */
export function HourlyLeavePage() {
  const feature = useCompanyFeatureScreen(COMPANY_FEATURE.HourlyLeave)
  const enabled = feature === 'on'
  const [items, setItems] = useState<HourlyLeave[] | null>(null)
  const [loadFailed, setLoadFailed] = useState(false)
  // The server's word wins over the remembered switch: turned off while this screen was open, it says so here.
  const [serverOff, setServerOff] = useState(false)
  const [date, setDate] = useState(companyToday())
  const [from, setFrom] = useState('')
  const [to, setTo] = useState('')
  const [reason, setReason] = useState('')
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState<{ kind: 'ok' | 'err'; text: string } | null>(null)
  const [confirming, setConfirming] = useState<string | null>(null)
  const [online, setOnline] = useState(typeof navigator === 'undefined' ? true : navigator.onLine)
  const requestId = useRef(newRequestId())

  const load = useCallback(async () => {
    setLoadFailed(false)
    try {
      const r = await getMyHourlyLeaves()
      if (r.status === 200 && Array.isArray(r.data)) setItems(r.data)
      else if (r.data && !Array.isArray(r.data) && r.data.error === 'FeatureDisabled') setServerOff(true)
      else setLoadFailed(true)
    } catch {
      setLoadFailed(true)
    }
  }, [])

  // Nothing is asked of a server that would refuse it: switched off, the screen only says so.
  useEffect(() => { if (enabled) void load() }, [enabled, load])

  useEffect(() => {
    const up = () => setOnline(true)
    const down = () => setOnline(false)
    window.addEventListener('online', up)
    window.addEventListener('offline', down)
    return () => {
      window.removeEventListener('online', up)
      window.removeEventListener('offline', down)
    }
  }, [])

  const minutes = minutesBetween(from, to)
  const problem = from || to || reason ? formProblem(from, to, reason) : null

  async function submit(e: React.FormEvent) {
    e.preventDefault()
    const issue = formProblem(from, to, reason)
    if (issue) {
      setMessage({ kind: 'err', text: issue })
      return
    }
    setBusy(true)
    setMessage(null)
    try {
      const r = await requestHourlyLeave({ date, from, to, reason: reason.trim(), clientRequestId: requestId.current })
      if ((r.status === 201 || r.status === 200) && r.data && !('error' in r.data)) {
        setMessage({ kind: 'ok', text: 'Müraciət göndərildi. Rəhbər qərar verəndə xəbər alacaqsınız.' })
        setFrom('')
        setTo('')
        setReason('')
        requestId.current = newRequestId()
        await load()
      } else {
        const code = r.data && 'error' in r.data ? r.data.error : undefined
        if (code === 'FeatureDisabled') setServerOff(true)
        setMessage({ kind: 'err', text: errorText(code) })
        // A refusal is final for this request: the next try is a new one.
        requestId.current = newRequestId()
      }
    } catch {
      // No answer: keep the same id, so pressing again cannot file the request twice.
      setMessage({ kind: 'err', text: 'Bağlantı alınmadı. Yenidən göndərin — eyni müraciət ikinci dəfə yazılmayacaq.' })
    } finally {
      setBusy(false)
    }
  }

  async function withdraw(id: string) {
    if (confirming !== id) {
      setConfirming(id)
      return
    }
    setConfirming(null)
    try {
      const r = await cancelHourlyLeave(id)
      if (r.status === 200) await load()
      else setMessage({ kind: 'err', text: errorText(r.data && 'error' in r.data ? r.data.error : undefined) })
    } catch {
      setMessage({ kind: 'err', text: 'Bağlantı alınmadı. Yenidən cəhd edin.' })
    }
  }

  return (
    <div className="min-h-dvh bg-slate-50 pb-10">
      <SubPageHeader title="Saatlıq icazə" back="/menu" />
      <main className="mx-auto flex max-w-xl flex-col gap-4 px-4 pt-4">
        {feature === 'asking' && (
          <p className="rounded-3xl border border-slate-100 bg-white p-4 text-sm text-slate-500 shadow-sm" role="status">Yüklənir…</p>
        )}
        {(feature === 'off' || serverOff) && (
          <p className="rounded-3xl border border-slate-100 bg-white p-4 text-slate-700 shadow-sm" role="status">
            Saatlıq icazə şirkətiniz üçün aktiv deyil.
          </p>
        )}

        {enabled && !serverOff && (
          <form onSubmit={submit} className="flex flex-col gap-3 rounded-3xl border border-slate-100 bg-white p-4 shadow-sm" noValidate>
            <h2 className="text-base font-bold text-slate-900">Yeni müraciət</h2>
            {!online && (
              <p className="rounded-2xl bg-amber-50 px-3 py-2 text-sm text-amber-900" role="status">
                İnternet yoxdur. Müraciət göndərmək üçün bağlantı lazımdır.
              </p>
            )}
            <label className="flex flex-col gap-1 text-sm font-semibold text-slate-700">
              Tarix
              <input
                type="date" value={date} min={companyToday(-7)} max={companyToday(60)} required
                onChange={(e) => setDate(e.target.value)}
                className="min-h-11 rounded-xl border border-slate-200 px-3 text-base text-slate-900"
              />
            </label>
            <div className="grid grid-cols-2 gap-3">
              <label className="flex flex-col gap-1 text-sm font-semibold text-slate-700">
                Başlanğıc
                <input
                  type="time" step={300} value={from} required onChange={(e) => setFrom(e.target.value)}
                  className="min-h-11 rounded-xl border border-slate-200 px-3 text-base text-slate-900"
                />
              </label>
              <label className="flex flex-col gap-1 text-sm font-semibold text-slate-700">
                Bitmə
                <input
                  type="time" step={300} value={to} required onChange={(e) => setTo(e.target.value)}
                  className="min-h-11 rounded-xl border border-slate-200 px-3 text-base text-slate-900"
                />
              </label>
            </div>
            <p className="text-sm text-slate-600" aria-live="polite">
              {minutes !== null ? <>Müddət: <span className="font-semibold text-slate-900">{durationLabel(minutes)}</span></> : 'Müddət saatları seçəndə hesablanır.'}
            </p>
            <label className="flex flex-col gap-1 text-sm font-semibold text-slate-700">
              Səbəb
              <textarea
                value={reason} maxLength={500} rows={3} required onChange={(e) => setReason(e.target.value)}
                placeholder="Məsələn: həkim qəbulu"
                className="rounded-xl border border-slate-200 px-3 py-2 text-base text-slate-900"
              />
            </label>
            {problem && !message && <p className="text-sm text-slate-600">{problem}</p>}
            {message && (
              <p
                role={message.kind === 'err' ? 'alert' : 'status'}
                className={`rounded-2xl px-3 py-2 text-sm ${message.kind === 'ok' ? 'bg-emerald-50 text-emerald-900' : 'bg-red-50 text-red-800'}`}
              >
                {message.text}
              </p>
            )}
            <button
              type="submit" disabled={busy || !online}
              className="min-h-12 rounded-2xl bg-blue-600 px-4 font-semibold text-white transition active:scale-[0.99] disabled:opacity-50"
            >
              {busy ? 'Göndərilir…' : 'Müraciət göndər'}
            </button>
          </form>
        )}

        {enabled && !serverOff && <section className="flex flex-col gap-2" aria-label="Müraciətlərim">
          <h2 className="px-1 text-base font-bold text-slate-900">Müraciətlərim</h2>
          {items === null && !loadFailed && (
            <div className="flex flex-col gap-2" aria-busy="true">
              {[0, 1].map((i) => <div key={i} className="h-20 animate-pulse rounded-3xl bg-slate-100 motion-reduce:animate-none" />)}
            </div>
          )}
          {loadFailed && (
            <div className="rounded-3xl border border-red-100 bg-white p-4 text-sm text-red-800 shadow-sm" role="alert">
              Müraciətlər yüklənmədi.{' '}
              <button type="button" onClick={() => void load()} className="font-semibold underline">Yenidən cəhd et</button>
            </div>
          )}
          {items !== null && items.length === 0 && (
            <p className="rounded-3xl border border-slate-100 bg-white p-4 text-sm text-slate-600 shadow-sm">Hələ müraciətiniz yoxdur.</p>
          )}
          {items?.map((l) => (
            <article key={l.id} className="flex flex-col gap-1 rounded-3xl border border-slate-100 bg-white p-4 shadow-sm">
              <div className="flex items-center justify-between gap-2">
                <span className="font-semibold text-slate-900">
                  {dateLabel(l.date)} · <span className="whitespace-nowrap">{l.from}–{l.to}</span>
                </span>
                <span className={`shrink-0 rounded-full px-2.5 py-0.5 text-xs font-semibold ring-1 ${CHIP[l.status]}`}>
                  {STATUS_LABEL[l.status]}
                </span>
              </div>
              <span className="text-sm text-slate-600">
                {durationLabel(l.minutes)}{l.status === 'Approved' && !l.isPaid ? ' · ödənişsiz' : ''}
              </span>
              <p className="text-sm text-slate-700">{l.reason}</p>
              {l.decisionNote && (
                <p className="text-sm text-slate-600">Rəhbər{l.decidedByName ? ` (${l.decidedByName})` : ''}: {l.decisionNote}</p>
              )}
              {l.requestedByName && <p className="text-xs text-slate-500">Yazan: {l.requestedByName}</p>}
              {l.status === 'Pending' && (
                <button
                  type="button" onClick={() => void withdraw(l.id)}
                  className="mt-1 min-h-11 self-start rounded-xl px-3 text-sm font-semibold text-red-700 ring-1 ring-red-200 active:bg-red-50"
                >
                  {confirming === l.id ? 'Təsdiq üçün yenidən toxunun' : 'Geri götür'}
                </button>
              )}
            </article>
          ))}
        </section>}
      </main>
    </div>
  )
}
