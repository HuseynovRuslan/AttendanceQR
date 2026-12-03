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
// Side-effect import: registers the beforeinstallprompt listener BEFORE React renders. The event
// fires early and is never replayed, so a listener added later would miss it entirely.
import './lib/installPrompt'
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

ReactDOM.createRoot(document.getElementById('root')!).render(
  <React.StrictMode>
    <BrowserRouter>
      <BrandingProvider>
        <AuthProvider>
          <App />
        </AuthProvider>
      </BrandingProvider>
    </BrowserRouter>
  </React.StrictMode>,
)
