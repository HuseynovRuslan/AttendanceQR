import { readFileSync, readdirSync, statSync } from 'node:fs'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { brotliDecompressSync } from 'node:zlib'
import { describe, expect, it } from 'vitest'

/**
 * The panel's typeface must hold every letter the panel writes. Manrope had no capital «Ə» and no «₼», and each device
 * drew them in a font of its own. Read here: the hosted woff2 files themselves and the unicode-range the browser goes by.
 */
const ROOT = fileURLToPath(new URL('../../../../', import.meta.url))
const FONT_CSS = readFileSync(join(ROOT, 'src/fonts.css'), 'utf8')
const NEEDED = 'Ə ə Ğ ğ I ı İ i Ö ö Ş ş Ç ç Ü ü ₼ № Ё ё Щ щ 0123456789 → ≥ × – — « » “ ” … ·'

/** The tags a woff2 table directory writes as a number (the first 14 of the standard's list are enough: cmap is 0). */
const CMAP = 0
const GLYF = 10
const LOCA = 11
const TAG_WRITTEN_OUT = 63

/** The code points a woff2 file can draw: its cmap table, formats 4 and 12. */
function charactersOf(path: string): Set<number> {
  const file = readFileSync(path)
  expect(file.toString('latin1', 0, 4)).toBe('wOF2')
  const tableCount = file.readUInt16BE(12)
  const compressedSize = file.readUInt32BE(20)
  let at = 48
  const readBase128 = () => {
    let value = 0
    for (;;) {
      const byte = file[at++]
      value = value * 128 + (byte & 127)
      if (byte < 128) return value
    }
  }
  let offset = 0
  let cmapStart = -1
  for (let i = 0; i < tableCount; i += 1) {
    const flags = file[at++]
    const tag = flags & 63
    if (tag === TAG_WRITTEN_OUT) at += 4
    const originalLength = readBase128()
    const version = flags >> 6
    const isTransformed = tag === GLYF || tag === LOCA ? version !== 3 : version !== 0
    const length = isTransformed ? readBase128() : originalLength
    if (tag === CMAP) cmapStart = offset
    offset += length
  }
  const cmap = brotliDecompressSync(file.subarray(at, at + compressedSize)).subarray(cmapStart)
  const found = new Set<number>()
  for (let i = 0; i < cmap.readUInt16BE(2); i += 1) {
    const table = cmap.subarray(cmap.readUInt32BE(4 + i * 8 + 4))
    const format = table.readUInt16BE(0)
    if (format === 4) {
      const size = table.readUInt16BE(6)
      for (let s = 0; s < size; s += 2) {
        const end = table.readUInt16BE(14 + s)
        const start = table.readUInt16BE(16 + size + s)
        for (let code = start; code <= end && code < 0xffff; code += 1) found.add(code)
      }
    }
    if (format === 12) {
      for (let g = 0; g < table.readUInt32BE(12); g += 1) {
        for (let code = table.readUInt32BE(16 + g * 12); code <= table.readUInt32BE(20 + g * 12); code += 1) found.add(code)
      }
    }
  }
  return found
}

function inRange(range: string, code: number): boolean {
  return range.split(',').some((part) => {
    const [first, last = first] = part.trim().replace('U+', '').split('-').map((hex) => parseInt(hex, 16))
    return code >= first && code <= last
  })
}

const faces = [...FONT_CSS.matchAll(/@font-face \{([^}]+)\}/g)].filter(([, body]) => body.includes("'Onest'")).map(([, body]) => ({
  path: join(ROOT, 'public', /url\('([^']+)'\)/.exec(body)![1]),
  range: /unicode-range: ([^;]+);/.exec(body)![1],
}))

function filesUnder(folder: string, end: RegExp): string[] {
  return readdirSync(folder).flatMap((name) => {
    const path = join(folder, name)
    if (statSync(path).isDirectory()) return filesUnder(path, end)
    return end.test(name) ? [path] : []
  })
}

describe("the panel's typeface", () => {
  it('has every letter, digit and sign in the hosted files', () => {
    const drawn = faces.map((face) => ({ ...face, characters: charactersOf(face.path) }))
    const missing = [...NEEDED].filter((sign) => sign !== ' ').filter((sign) => {
      const code = sign.codePointAt(0)!
      return !drawn.some((face) => inRange(face.range, code) && face.characters.has(code))
    })
    expect(missing).toEqual([])
  })

  it('would notice a missing letter: Manrope has no capital «Ə»', () => {
    const manrope = ['latin', 'latin-ext', 'cyrillic'].map((part) => charactersOf(join(ROOT, `public/fonts/manrope-${part}.woff2`)))
    expect(manrope.some((characters) => characters.has('ə'.codePointAt(0)!))).toBe(true)
    expect(manrope.some((characters) => characters.has('Ə'.codePointAt(0)!))).toBe(false)
  })

  it('is the only one the panel names, by the name theme.css gives it', () => {
    const own = [...filesUnder(join(ROOT, 'src/pages/admin'), /\.(css|tsx)$/), join(ROOT, 'src/theme.css'), join(ROOT, 'src/pages/approvals/approvals.css')]
    const named = own.filter((path) => /font-?family:[^;,]*(Manrope|Inter\b|Onest)/i.test(readFileSync(path, 'utf8')))
    expect(named.map((path) => path.slice(ROOT.length).replace(/\\/g, '/'))).toEqual([])
    expect(readFileSync(join(ROOT, 'src/theme.css'), 'utf8')).toContain("--app-font:'Manrope',sans-serif")
    expect(readFileSync(join(ROOT, 'src/pages/admin/menu/menu.css'), 'utf8')).toContain("--app-font: 'Onest', 'Panel Signs', sans-serif")
  })

  it('is never heavier than 700', () => {
    expect(faces).toHaveLength(4)
    expect(FONT_CSS.match(/font-family: 'Onest';\s+font-style: normal;\s+font-weight: 400 700;/g)).toHaveLength(faces.length)
  })
})

describe('theme.css', () => {
  const theme = readFileSync(join(ROOT, 'src/theme.css'), 'utf8')

  it('uses no colour it does not define', () => {
    const used = new Set([...theme.matchAll(/var\((--c\d+)\)/g)].map(([, name]) => name))
    expect([...used].filter((name) => !theme.includes(`${name}:#`))).toEqual([])
  })

  it('writes no sign that a screen cannot draw', () => {
    // The arrow of the dashboard's cards had become an unprintable sign and an «A».
    expect([...theme].filter((sign) => /[\u0080-\u009f]/.test(sign))).toEqual([])
  })
})
