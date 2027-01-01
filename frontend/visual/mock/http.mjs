/** How a route says anything other than «200 with this JSON». */
export const reply = (status, json) => ({ __reply: true, status, json })
export const raw = (body, contentType) => ({ __reply: true, status: 200, body, contentType })
export const notFound = (error) => reply(404, { error })

/** Marks a route the server gives only to a company administrator; anybody else gets its 403. */
export const adminOnly = (handler) => Object.assign((w, req) => (w.role === 'admin' ? handler(w, req) : reply(403, null)), { needs: 'admin' })
/** The branch manager's own endpoints: closed to the administrator, as on the server. */
export const managerOnly = (handler) => Object.assign((w, req) => (w.role === 'manager' || w.role === 'restricted' ? handler(w, req) : reply(403, null)), { needs: 'manager' })

/** A spreadsheet nobody will open: enough bytes for the page to start its download. */
export const workbook = () => raw(Buffer.from('PK\u0005\u0006' + '\0'.repeat(18), 'latin1'), 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet')
