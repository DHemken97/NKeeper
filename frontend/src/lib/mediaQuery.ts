import { useSyncExternalStore } from 'react'

/** Operated by fingers: no hover, no right-click. */
export const TOUCH = '(pointer: coarse)'

/** A phone, held upright or sideways: too small for menus that open beside each other. */
export const PHONE = '(max-width: 600px), (pointer: coarse) and (max-width: 768px), (pointer: coarse) and (max-height: 500px)'

/** Whether a CSS media query matches, kept up to date (e.g. when the phone is turned). */
export function useMediaQuery(query: string): boolean {
  return useSyncExternalStore(
    (onChange) => {
      const list = window.matchMedia?.(query)
      list?.addEventListener('change', onChange)
      return () => list?.removeEventListener('change', onChange)
    },
    () => window.matchMedia?.(query).matches ?? false,
  )
}
