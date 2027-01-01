/**
 * Seeded randomness. Every value is drawn from a NAME («late:emp12:2026-12-03»), never from a running
 * counter: adding a mock in one place must not move the data of another, or a before/after pair of
 * pictures would show the mocks changing instead of the design.
 */

function hash(text) {
  let h = 2166136261
  for (let i = 0; i < text.length; i++) {
    h ^= text.charCodeAt(i)
    h = Math.imul(h, 16777619)
  }
  // Final mixing: names that differ in one character must land far apart.
  h ^= h >>> 16
  h = Math.imul(h, 2246822507)
  h ^= h >>> 13
  h = Math.imul(h, 3266489909)
  return (h ^ (h >>> 16)) >>> 0
}

/** 0 ≤ x < 1, always the same for the same name. */
export const rand = (name) => hash(name) / 4294967296

/** An integer from min to max, both included. */
export const randInt = (name, min, max) => min + Math.floor(rand(name) * (max - min + 1))

export const chance = (name, p) => rand(name) < p

export const pick = (name, list) => list[Math.floor(rand(name) * list.length)]

/** A GUID-shaped id. The server's ids are GUIDs and some code checks the shape. */
export function guid(name) {
  const hex = [0, 1, 2, 3].map((i) => hash(`${i}|${name}`).toString(16).padStart(8, '0')).join('')
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-4${hex.slice(13, 16)}-a${hex.slice(17, 20)}-${hex.slice(20, 32)}`
}
