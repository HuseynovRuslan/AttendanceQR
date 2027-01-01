/**
 * A dropped connection as an answer with status 0 instead of an exception.
 *
 * apiRequest throws when the network goes, and an awaited call that throws leaves everything after it undone: a list says
 * «Yüklənir…» for good, a form stays busy and cannot even be closed. With this a page goes the way it goes for any
 * refusal: it says that it did not work and can try again. Only for the admin panel: the scan and its offline queue need
 * the exception.
 */
export function asAnswer<T extends { status: number }>(request: Promise<T>): Promise<T> {
  // Empty, not null: every caller looks at the status first and only then for an error code inside.
  return request.catch(() => ({ status: 0, data: {} }) as unknown as T)
}
