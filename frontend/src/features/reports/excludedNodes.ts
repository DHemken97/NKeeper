import type { Host } from '../inventory/types'
import { addressNodeId, hostNodeId } from './dependencyMap'

const STORAGE_KEY = 'nkeeper.dependencyMap.excluded'

/** The boxes left out of the dependency map ("h:<host id>" or "ip:<address>[@<location>]"), remembered in this browser. */
export function readExcluded(): string[] {
  try {
    const value: unknown = JSON.parse(localStorage.getItem(STORAGE_KEY) ?? '[]')
    return Array.isArray(value) ? value.filter((id): id is string => typeof id === 'string') : []
  } catch {
    return []
  }
}

export function storeExcluded(ids: readonly string[]): void {
  try {
    if (ids.length > 0) {
      localStorage.setItem(STORAGE_KEY, JSON.stringify(ids))
    } else {
      localStorage.removeItem(STORAGE_KEY)
    }
  } catch {
    // Not remembered: it still applies until the page closes.
  }
}

/** The excluded boxes with the names to show for them; hosts that no longer exist are left out. */
export function namedExclusions(ids: readonly string[], hosts: readonly Host[]): { id: string; label: string }[] {
  const names = new Map(hosts.map((h) => [hostNodeId(h.id), h.name]))
  const addressPrefix = addressNodeId('')
  return ids.flatMap((id) => {
    const label = id.startsWith(addressPrefix) ? id.slice(addressPrefix.length).replace(/@(.*)$/, ' ($1)') : names.get(id)
    return label ? [{ id, label }] : []
  })
}
