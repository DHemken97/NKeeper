import { vi } from 'vitest'

/** Pretends to be a device: the media queries that `matches` accepts apply, and no others. */
export function mockMedia(matches: (query: string) => boolean) {
  vi.stubGlobal('matchMedia', (query: string) => ({ matches: matches(query), addEventListener: () => {}, removeEventListener: () => {} }))
}
