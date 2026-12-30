import { vi } from 'vitest'

export function jsonResponse(status: number, body?: unknown, headers: Record<string, string> = {}): Response {
  const contentType = status >= 400 ? 'application/problem+json' : 'application/json'
  return new Response(body === undefined ? null : JSON.stringify(body), {
    status,
    headers: body === undefined ? headers : { 'Content-Type': contentType, ...headers },
  })
}

type Handler = (url: string, init: RequestInit) => Response | Promise<Response>

/** Requests pages make in the background, answered unless a test routes them itself. */
const defaultRoutes: Record<string, Handler> = {
  'GET /api/settings/limits': () =>
    jsonResponse(200, {
      maxServicesPerHost: 100,
      maxCredentialsPerHost: 100,
      maxTagsPerHost: 50,
      scanUsersPreselectedUpTo: 10,
      zipReserveGigabytes: 5,
      bulkScanParallel: 4,
      bulkRdpScanParallel: 2,
      connectionNetworks: null,
      locationTags: null,
      updatedAtUtc: null,
      ceilingServices: 1000,
      ceilingCredentials: 1000,
      ceilingTags: 500,
      ceilingScanUsers: 1000,
      ceilingZipReserveGigabytes: 1000,
    }),
  'GET /api/admin/diagnostics': () =>
    jsonResponse(200, {
      enabled: true,
      maxMegabytes: 200,
      minMegabytes: 20,
      ceilingMegabytes: 10240,
      sizeBytes: 2048,
      oldestUtc: '2026-11-01T10:00:00Z',
      newestUtc: '2026-11-06T10:00:00Z',
      lastDownloadedUtc: null,
      droppedUtc: null,
      pausedForDiskSpace: false,
      writeError: null,
      directory: '/var/lib/nkeeper/diagnostics',
      version: '1.0',
    }),
}

/** Replaces global fetch with a route table keyed by "METHOD /path". Unmatched calls fail the test. */
export function mockFetch(routes: Record<string, Handler>) {
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init: RequestInit = {}) => {
    const url = typeof input === 'string' ? input : input.toString()
    const key = `${init.method ?? 'GET'} ${new URL(url, 'http://localhost').pathname}`
    const handler = routes[key] ?? defaultRoutes[key]
    if (!handler) {
      throw new Error(`Unexpected request: ${key}`)
    }
    return handler(url, init)
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

export const antiforgeryRoute = {
  'GET /api/auth/antiforgery': () => jsonResponse(200, { token: 'csrf-token-1', headerName: 'X-XSRF-TOKEN' }),
}
