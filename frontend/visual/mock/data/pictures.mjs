import { deflateSync } from 'node:zlib'
import { rand } from './random.mjs'

/** Pictures the app asks for: selfies (a neutral drawn head, never a photo of anybody) and map tiles. */

/** A grey-blue bust; the tint and the head's place follow from the name, so two people look different. */
export function selfie(name) {
  const hue = Math.round(rand(`hue:${name}`) * 360)
  const x = 150 + Math.round((rand(`x:${name}`) - 0.5) * 24)
  return `<svg xmlns="http://www.w3.org/2000/svg" width="300" height="400" viewBox="0 0 300 400">
<rect width="300" height="400" fill="hsl(${hue} 14% 78%)"/>
<rect y="270" width="300" height="130" fill="hsl(${hue} 12% 70%)"/>
<path d="M${x - 105} 400c0-78 46-118 105-118s105 40 105 118z" fill="hsl(${hue} 18% 42%)"/>
<rect x="${x - 22}" y="226" width="44" height="66" rx="18" fill="hsl(28 22% 58%)"/>
<ellipse cx="${x}" cy="172" rx="58" ry="74" fill="hsl(28 26% 66%)"/>
<path d="M${x - 62} 168c-4-62 26-88 62-88s66 26 62 88c-12-34-30-46-62-46s-50 12-62 46z" fill="hsl(${hue} 10% 26%)"/>
</svg>`
}

// ── a PNG without a library: signature, IHDR, one IDAT, IEND ────────────────────────────────────────────────

const crcTable = Array.from({ length: 256 }, (_, n) => {
  let c = n
  for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1
  return c >>> 0
})
const crc32 = (buffer) => {
  let c = 0xffffffff
  for (const byte of buffer) c = crcTable[(c ^ byte) & 0xff] ^ (c >>> 8)
  return (c ^ 0xffffffff) >>> 0
}
function chunk(type, data) {
  const body = Buffer.concat([Buffer.from(type, 'latin1'), data])
  const out = Buffer.alloc(body.length + 8)
  out.writeUInt32BE(data.length, 0)
  body.copy(out, 4)
  out.writeUInt32BE(crc32(body), body.length + 4)
  return out
}

/** A 256×256 map tile: flat land with a few pale streets, the same for every address. */
function drawTile() {
  const size = 256
  const raw = Buffer.alloc((size * 3 + 1) * size)
  for (let y = 0; y < size; y++) {
    const line = y * (size * 3 + 1)
    for (let x = 0; x < size; x++) {
      const street = x % 128 < 7 || y % 86 < 5 || Math.abs(((x + y) % 256) - 128) < 3
      const park = x > 150 && x < 226 && y > 104 && y < 160
      const [r, g, b] = street ? [252, 252, 250] : park ? [214, 228, 208] : [233, 232, 227]
      raw.set([r, g, b], line + 1 + x * 3)
    }
  }
  const header = Buffer.alloc(13)
  header.writeUInt32BE(size, 0)
  header.writeUInt32BE(size, 4)
  header.set([8, 2, 0, 0, 0], 8)
  return Buffer.concat([Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), chunk('IHDR', header), chunk('IDAT', deflateSync(raw)), chunk('IEND', Buffer.alloc(0))])
}
export const MAP_TILE = drawTile()
