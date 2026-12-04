import { Component, type ErrorInfo, type ReactNode } from 'react'
import { reportClientError } from '../lib/clientErrors'

/**
 * A screen that throws while it draws.
 *
 * With no boundary anywhere, React takes the whole app down: a white page, nothing to tap, nothing to read — on the
 * phone of somebody standing at a poster (audit 03.12.2026, P1-5). This keeps a way out on screen, says what happened
 * in words a person can act on, and sends the error to the server (anonymous, see clientErrors). A check-in already
 * made is not lost by a screen failing: it is on the server, or kept on the phone.
 */
export class ErrorBoundary extends Component<{ children: ReactNode }, { failed: boolean }> {
  state = { failed: false }

  static getDerivedStateFromError(): { failed: boolean } {
    return { failed: true }
  }

  componentDidCatch(error: Error, info: ErrorInfo): void {
    reportClientError(error, info.componentStack ? 'render' : undefined)
  }

  render(): ReactNode {
    if (!this.state.failed) return this.props.children
    return (
      <div role="alert" style={{ minHeight: '100vh', display: 'grid', placeItems: 'center', padding: 24, fontFamily: 'system-ui, sans-serif' }}>
        <div style={{ maxWidth: 360, textAlign: 'center' }}>
          <div style={{ fontSize: 40 }}>⚠️</div>
          <h1 style={{ fontSize: 20, fontWeight: 800, margin: '12px 0 8px' }}>Ekranda xəta baş verdi</h1>
          <p style={{ fontSize: 14, color: '#475569', margin: '0 0 20px' }}>
            Səhifəni yeniləyin. Etdiyiniz giriş-çıxış itmir — serverdə və ya telefonda saxlanılıb.
          </p>
          <button
            type="button"
            onClick={() => window.location.reload()}
            style={{ width: '100%', padding: '12px 16px', borderRadius: 12, border: 0, background: '#2563eb', color: '#fff', fontWeight: 700, fontSize: 16 }}
          >
            Səhifəni yenilə
          </button>
          <button
            type="button"
            onClick={() => { window.location.href = '/' }}
            style={{ width: '100%', marginTop: 10, padding: '10px 16px', borderRadius: 12, border: '1px solid #cbd5e1', background: '#fff', color: '#0f172a', fontWeight: 600, fontSize: 15 }}
          >
            Ana səhifəyə qayıt
          </button>
        </div>
      </div>
    )
  }
}
