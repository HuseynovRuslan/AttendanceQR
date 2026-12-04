import { useEffect, useState } from 'react'
import { useAuth } from '../auth/AuthContext'
import { dismissLeftScan, LEFT_SCAN_CHANGED, leftScanFor, type LeftScan, type LeftScanCard } from '../lib/leftScan'

const LOOK: Record<LeftScanCard['tone'], { box: string; head: string; text: string; icon: string }> = {
  green: { box: 'border-emerald-200 bg-emerald-50', head: 'text-emerald-900', text: 'text-emerald-800', icon: '✓' },
  red: { box: 'border-red-200 bg-red-50', head: 'text-red-900', text: 'text-red-800', icon: '✕' },
  yellow: { box: 'border-amber-200 bg-amber-50', head: 'text-amber-900', text: 'text-amber-800', icon: '!' },
  // Kept on the phone, not yet on the server — waiting, not wrong (see ScanPage's saveLocally).
  pending: { box: 'border-amber-200 bg-amber-50', head: 'text-amber-900', text: 'text-amber-800', icon: '⏳' },
}

/**
 * What became of a scan whose screen was closed before its card came up (lib/leftScan).
 *
 * Closing the scan screen after the poster has been read does not cancel the scan — it goes on without a photo — so
 * the person must be told where it ended: recorded, refused, or kept on the phone. Without this the only trace was a
 * home card that might not have caught up yet, and «did it work?» is exactly the doubt that makes people scan again.
 */
export function LeftScanNotice() {
  const { employeeId } = useAuth()
  const [item, setItem] = useState<LeftScan | null>(() => leftScanFor(employeeId))

  useEffect(() => {
    const refresh = () => setItem(leftScanFor(employeeId))
    refresh()
    window.addEventListener(LEFT_SCAN_CHANGED, refresh)
    return () => window.removeEventListener(LEFT_SCAN_CHANGED, refresh)
  }, [employeeId])

  if (!item) return null
  const { card, noPhoto } = item
  const look = LOOK[card?.tone ?? 'pending']

  return (
    <div className={`rounded-3xl border p-4 ${look.box}`} role="status">
      <div className={`font-bold ${look.head}`}>{card ? `${look.icon} ${card.title}` : '⏳ Skanınız göndərilir…'}</div>
      {card?.warn && <div className={`mt-1 text-sm font-bold ${look.text}`}>{card.warn}</div>}
      {card?.detail && <div className={`mt-1 text-sm ${look.text}`}>{card.detail}</div>}
      {card?.note && <div className={`mt-1 text-sm ${look.text}`}>{card.note}</div>}
      <div className={`mt-2 text-xs ${look.text}`}>
        {noPhoto
          ? 'Şəkil çəkilmədi: skan ekranı şəkildən əvvəl bağlandı.'
          : card ? 'Skan ekranı nəticədən əvvəl bağlandı.' : 'Skan ekranı bağlandı — nəticə burada görünəcək.'}
      </div>
      {card && (
        <button
          onClick={dismissLeftScan}
          className={`mt-3 rounded-xl border bg-white px-3 py-1.5 text-sm font-semibold ${look.box.split(' ')[0]} ${look.head}`}
        >
          Anladım
        </button>
      )}
    </div>
  )
}
