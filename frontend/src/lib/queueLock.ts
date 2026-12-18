// The per-queue "running" promise joins callers in one tab only. A tab refreshing
// after an account switch shares the other tab's storage. Read the queue *inside*
// the lock, after the first tab has settled its rows. Each queue moves independently.
export async function withQueueLock(queue: 'scans' | 'visits' | 'failures', drain: () => Promise<void>): Promise<void> {
  if (typeof navigator === 'undefined' || !navigator.locks) return drain()
  await navigator.locks.request(`attendanceqr:${queue}`, drain)
}
