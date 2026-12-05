import React from 'react'
import ReactDOM from 'react-dom/client'
import { BrowserRouter } from 'react-router-dom'
import App from './App'
import { AuthProvider } from './auth/AuthContext'
import { BrandingProvider } from './branding/BrandingContext'
import { initDevice } from './lib/device'
import { registerServiceWorker } from './lib/registerSW'
import { initNativePush } from './lib/push'
import { applyLiteMode } from './lib/lite'
import { startClientErrorReports } from './lib/clientErrors'
import { startChunkRecovery } from './lib/chunkLoad'
import { ErrorBoundary } from './components/ErrorBoundary'
// Side-effect import: registers the beforeinstallprompt listener BEFORE React renders. The event
// fires early and is never replayed, so a listener added later would miss it entirely.
import './lib/installPrompt'
// The typefaces, served from this site rather than fonts.googleapis.com (P2-11) — before the rest of the CSS.
import './fonts.css'
import './index.css'
import './theme.css'

// An old phone gets the same screens without the blur and glow it cannot draw in time. Before the
// first render, so nothing is painted the expensive way even once.
applyLiteMode()

// Request persistent storage + self-heal the device id from its IndexedDB mirror BEFORE the app
// renders (so the first scan uses the recovered id, not a fresh one). Best-effort, never blocks.
void initDevice()

// Register the app-shell service worker so the PWA opens with no connection (prerequisite for offline
// check-in). Production only; never blocks render.
registerServiceWorker()

// Native app only: wire FCM push listeners and refresh the device token on open. No-op in a browser.
initNativePush()

// What nobody caught, sent to the server — anonymous, a few per load (lib/clientErrors, audit P1-5).
startClientErrorReports()

// A lazy chunk's stylesheet that would not load reloads the page once (lib/chunkLoad, N3).
startChunkRecovery()

ReactDOM.createRoot(document.getElementById('root')!).render(
  <React.StrictMode>
    {/* A screen that throws while it draws gets a way out instead of a white page (components/ErrorBoundary). */}
    <ErrorBoundary>
      <BrowserRouter>
        <BrandingProvider>
          <AuthProvider>
            <App />
          </AuthProvider>
        </BrandingProvider>
      </BrowserRouter>
    </ErrorBoundary>
  </React.StrictMode>,
)
