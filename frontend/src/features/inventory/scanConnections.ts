/**
 * Over HTTP/1.1 a browser opens at most 6 connections to a server, for all its tabs together, and a scan
 * holds one until it ends (minutes). With all 6 taken every other page waits, so scans leave some free.
 */
export const HTTP1_SCANS = 3

/** Whether the page came over HTTP/2 or 3, where any number of requests share one connection. */
export function sharesOneConnection(): boolean {
  const [page] = performance.getEntriesByType?.('navigation') ?? []
  const protocol = (page as PerformanceNavigationTiming | undefined)?.nextHopProtocol
  return protocol === 'h2' || protocol === 'h3'
}

/** How many scans of each kind to run at once: as set in Settings ▸ Limits, or fewer over HTTP/1.1. */
export function scanPoolSizes(
  others: { waiting: number; atOnce: number },
  rdp: { waiting: number; atOnce: number },
  shared = sharesOneConnection(),
): { others: number; rdp: number } {
  const size = (pool: { waiting: number; atOnce: number }) => Math.min(Math.max(1, pool.atOnce), pool.waiting)
  if (shared) {
    return { others: size(others), rdp: size(rdp) }
  }
  const rdpSize = Math.min(size(rdp), others.waiting > 0 ? 1 : HTTP1_SCANS)
  return { others: Math.min(size(others), HTTP1_SCANS - rdpSize), rdp: rdpSize }
}
