import { importWithRetry } from './chunkLoad'
import { memoizeModule } from './staleBundle'

/**
 * The QR library, loaded on demand and once — the same loader for the idle prefetch (App.tsx) and the scan screen, so
 * the copy warmed at idle is the one the camera uses. Its file is asked for again twice when it does not load (a weak
 * line), and a failure is never remembered (memoizeModule): the next attempt touches the network again.
 */
export const loadScannerModule = memoizeModule(() => importWithRetry(() => import('html5-qrcode')))
