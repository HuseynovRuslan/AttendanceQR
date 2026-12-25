import type { ReactNode } from 'react'
import { Link } from 'react-router-dom'

/**
 * The text an employee agrees to or refuses, and the two buttons — the only copy of it. Shown once before the first
 * selfie in the iPhone app (FaceConsentGate) and at any time from the profile (FaceConsentPage).
 *
 * Every line is something the server really does (FaceConsent.cs, PhotoUploadWorker, PhotoCleanupJob; who can open a
 * photo — SuperAdminController.Hq too). Change what it
 * promises — another service, a longer time — and FACE_CONSENT_TEXT goes up with the server's FaceConsent.CurrentText,
 * so everybody is asked again.
 *
 * The buttons look the same and stand side by side, so no phone shows one without the other: a refusal that is harder
 * to find is not a free answer.
 */
export function FaceConsentCard({ busy, error, onAnswer }: {
  busy: boolean
  error?: string | null
  onAnswer: (agree: boolean) => void
}) {
  return (
    <div className="rounded-3xl border border-slate-200 bg-white p-5 shadow-sm">
      <p className="text-sm text-slate-700">
        Girişi başqasının yox, sizin etdiyinizi yoxlamaq üçün skan anında çəkilən selfini avtomatik müqayisə etməyə
        icazə verirsinizmi?
      </p>

      <div className="mt-4 space-y-3">
        <Item icon="📸" title="Nə müqayisə olunur">
          Selfiniz əvvəl saxlanılmış şəklinizlə. Belə şəkil yoxdursa, ilk selfiniz bunun üçün saxlanılır.
        </Item>
        <Item icon="☁️" title="Şəkil kimə göndərilir">
          Müqayisəni <b>Amazon Rekognition</b> xidməti aparır — hər iki şəkil Amazon-un serverinə göndərilir. Şəkillər{' '}
          <b>Cloudflare R2</b>-də saxlanılır.
        </Item>
        <Item icon="👁️" title="Kim görür">
          İş yerinizin səlahiyyətli əməkdaşları şəkli və uyğunluq faizini görür. Şübhəli girişi araşdırmaq üçün QRLog
          operatoru da şəkli aça bilər.
        </Item>
        <Item icon="🗓️" title="Nə qədər saxlanılır">
          Selfilər 90 gün. Müqayisə üçün saxlanılan şəkil razılığınızı geri götürəndə silinir.
        </Item>
      </div>

      <p className="mt-4 rounded-2xl bg-slate-50 p-3 text-sm text-slate-700">
        <b>Razı olmasanız:</b> girişiniz yenə yazılır. Selfi çəkilir, amma Amazon-a göndərilmir və müqayisə olunmur —
        ona rəhbəriniz baxır.
      </p>

      {error && <p role="alert" className="mt-3 rounded-xl bg-red-50 p-3 text-sm text-red-700">{error}</p>}

      <div className="mt-4 grid grid-cols-2 gap-2">
        {([[false, 'Razı deyiləm'], [true, 'Razıyam']] as const).map(([agree, label]) => (
          <button
            key={label}
            type="button"
            disabled={busy}
            onClick={() => onAnswer(agree)}
            className="rounded-2xl border-2 border-blue-600 bg-white px-2 py-3.5 text-base font-bold text-blue-700 disabled:opacity-50"
          >
            {label}
          </button>
        ))}
      </div>

      <p className="mt-3 text-center text-xs text-slate-500">
        Qərarınızı istənilən vaxt «Profil» → «Üz müqayisəsi» bölməsində dəyişə bilərsiniz.{' '}
        <Link to="/privacy" className="font-semibold text-blue-600 underline underline-offset-2">Ətraflı</Link>
      </p>
    </div>
  )
}

function Item({ icon, title, children }: { icon: string; title: string; children: ReactNode }) {
  return (
    <div className="flex gap-3">
      <span aria-hidden="true" className="text-xl leading-none">{icon}</span>
      <span className="min-w-0">
        <span className="block text-sm font-bold text-slate-900">{title}</span>
        <span className="block text-sm text-slate-600">{children}</span>
      </span>
    </div>
  )
}
