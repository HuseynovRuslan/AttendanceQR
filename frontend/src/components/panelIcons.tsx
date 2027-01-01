import type { SVGProps } from 'react'
import { base } from './icons'

// The icons only the admin panel uses. They continue icons.tsx (same grid, same line) in a file of their own, because
// icons.tsx is part of what every employee's phone downloads first.
// Shapes from Lucide 1.96 (https://lucide.dev, ISC licence), copied as paths so that no package is needed.

export const IconPanelLeft = (p: SVGProps<SVGSVGElement>) => (
  <svg {...base} {...p}>
    <rect width="18" height="18" x="3" y="3" rx="2" />
    <path d="M9 3v18" />
  </svg>
)

export const IconInbox = (p: SVGProps<SVGSVGElement>) => (
  <svg {...base} {...p}>
    <polyline points="22 12 16 12 14 15 10 15 8 12 2 12" />
    <path d="M5.45 5.11 2 12v6a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2v-6l-3.45-6.89A2 2 0 0 0 16.76 4H7.24a2 2 0 0 0-1.79 1.11" />
  </svg>
)
