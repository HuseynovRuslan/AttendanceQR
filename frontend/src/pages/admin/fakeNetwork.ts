/**
 * For the component tests only: a server that answers by path. An answer may also be a promise — one the test lets go by
 * hand, to put two answers in the wrong order — or 'drop': the connection went, and the request throws as the real one does.
 *
 * A test plugs it in like this:
 *   vi.mock('../../api/client', async (importOriginal) => ({
 *     ...(await importOriginal<typeof import('../../api/client')>()),
 *     apiRequest: (await import('./fakeNetwork')).fakeApiRequest,
 *   }))
 */

export type Answer = { status: number; data: unknown }

export const net = {
  /** 'GET /api/admin/locations' → its answer. The part after «?» is left out. A path that is not here answers 404. */
  routes: {} as Record<string, Answer | Promise<Answer> | 'drop'>,
  calls: [] as { method: string; path: string }[],
}

export async function fakeApiRequest(path: string, options?: { method?: string }): Promise<Answer> {
  const method = options?.method ?? 'GET'
  net.calls.push({ method, path })
  const answer = net.routes[`${method} ${path.split('?')[0]}`]
  if (answer === 'drop') throw new TypeError('Failed to fetch')
  return answer ?? { status: 404, data: { error: 'NotMocked' } }
}

export function resetNetwork() {
  net.routes = {}
  net.calls = []
}

export const OK = (data: unknown): Answer => ({ status: 200, data })

export function heldAnswer() {
  let release!: (answer: Answer) => void
  const promise = new Promise<Answer>((resolve) => { release = resolve })
  return { promise, release }
}
