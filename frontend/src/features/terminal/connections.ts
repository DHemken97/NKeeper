/** A program holding a connection (from ss -p). */
export interface MonitoredProcess {
  name: string
  pid: number
}

/** An open connection on the monitored host. Mirrors the API's MonitoredConnection. */
export interface MonitoredConnection {
  /** Stable across refreshes: protocol, local and remote endpoint. */
  id: string
  protocol: 'tcp' | 'udp'
  /** ESTAB, SYN-SENT, TIME-WAIT, CLOSE-WAIT… */
  state: string
  /** "in": to a port the host listens on; "out": the host connected. */
  direction: 'in' | 'out'
  localAddress: string
  localPort: number
  remoteAddress: string
  remotePort: number
  service: string | null
  receiveQueue: number
  sendQueue: number
  processes: MonitoredProcess[]
  user: string | null
  firstSeenUtc: string
  /** Already open when the monitor started: it's older than firstSeenUtc. */
  openAtStart: boolean
}

/** One reading of the host, as the server sends it. */
export interface ConnectionSnapshot {
  atUtc: string
  connections: MonitoredConnection[]
  /** How many sockets are listening (not listed). */
  listening: number
  /** Whether ss ran as root: without it, other users' connections show no program. */
  root: boolean
  /** Whether the user may close connections (manages the host, and the login can be root). */
  canClose: boolean
  problem: string | null
}

/**
 * A server the host talked to while the monitor was open (Preserve History): one row per direction,
 * protocol, remote address and service port, however many connections (and ephemeral ports) it took.
 */
export interface HistoryEntry {
  key: string
  direction: 'in' | 'out'
  protocol: 'tcp' | 'udp'
  remoteAddress: string
  /** The server side's port: the remote one going out, the host's own coming in. */
  port: number
  service: string | null
  programs: string[]
  users: string[]
  firstSeenUtc: string
  lastSeenUtc: string
  /** Distinct connections seen (each local and remote port pair counts once). */
  connections: number
  /** How many are open in the latest reading. */
  openNow: number
  /** Whether the first was already open when the monitor started. */
  openAtStart: boolean
}

/** The server side's port of a connection. */
export const servicePort = (c: MonitoredConnection) => (c.direction === 'out' ? c.remotePort : c.localPort)

export const historyKey = (c: MonitoredConnection) => `${c.direction}|${c.protocol}|${c.remoteAddress}|${servicePort(c)}`

/** The history with a new reading added: each connection under its server, every server's open count updated. */
export function mergeHistory(
  history: ReadonlyMap<string, HistoryEntry>,
  seenIds: ReadonlyMap<string, ReadonlySet<string>>,
  snapshot: ConnectionSnapshot,
): { history: Map<string, HistoryEntry>; seenIds: Map<string, Set<string>> } {
  const next = new Map([...history].map(([key, entry]) => [key, { ...entry, openNow: 0 }]))
  const ids = new Map([...seenIds].map(([key, set]) => [key, new Set(set)]))
  for (const c of snapshot.connections) {
    const key = historyKey(c)
    const seen = ids.get(key) ?? new Set<string>()
    ids.set(key, seen)
    seen.add(c.id)
    const entry = next.get(key)
    const programs = c.processes.map((p) => p.name)
    if (entry) {
      entry.lastSeenUtc = snapshot.atUtc
      entry.openNow += 1
      entry.connections = seen.size
      entry.programs = union(entry.programs, programs)
      entry.users = union(entry.users, c.user ? [c.user] : [])
      entry.service ??= c.service
    } else {
      next.set(key, {
        key,
        direction: c.direction,
        protocol: c.protocol,
        remoteAddress: c.remoteAddress,
        port: servicePort(c),
        service: c.service,
        programs: union([], programs),
        users: c.user ? [c.user] : [],
        firstSeenUtc: c.firstSeenUtc,
        lastSeenUtc: snapshot.atUtc,
        connections: 1,
        openNow: 1,
        openAtStart: c.openAtStart,
      })
    }
  }
  return { history: next, seenIds: ids }
}

function union(a: string[], b: string[]): string[] {
  return b.every((x) => a.includes(x)) ? a : [...new Set([...a, ...b])].sort()
}

/** Whether an address is the host talking to itself. */
export function isLoopback(address: string): boolean {
  return address === '::1' || /^127\./.test(address)
}

export interface ConnectionFilters {
  /** Matched against programs, PIDs, users, addresses, ports, services and states. */
  find: string
  direction: 'all' | 'in' | 'out'
  hideLoopback: boolean
}

/** The text a connection is found by, with the NKeeper host name of its remote address when there is one. */
function searchText(parts: (string | number | null | undefined)[]): string {
  return parts.filter((p) => p !== null && p !== undefined).join(' ').toLowerCase()
}

export function connectionMatches(c: MonitoredConnection, filters: ConnectionFilters, hostName?: string): boolean {
  if ((filters.direction !== 'all' && c.direction !== filters.direction) || (filters.hideLoopback && isLoopback(c.remoteAddress))) {
    return false
  }
  const find = filters.find.trim().toLowerCase()
  return (
    find === '' ||
    searchText([
      ...c.processes.flatMap((p) => [p.name, p.pid]),
      c.user,
      `${c.localAddress}:${c.localPort}`,
      `${c.remoteAddress}:${c.remotePort}`,
      c.service,
      c.state,
      c.protocol,
      hostName,
    ]).includes(find)
  )
}

export function historyMatches(e: HistoryEntry, filters: ConnectionFilters, hostName?: string): boolean {
  if ((filters.direction !== 'all' && e.direction !== filters.direction) || (filters.hideLoopback && isLoopback(e.remoteAddress))) {
    return false
  }
  const find = filters.find.trim().toLowerCase()
  return find === '' || searchText([...e.programs, ...e.users, `${e.remoteAddress}:${e.port}`, e.service, e.protocol, hostName]).includes(find)
}

/** "45 s", "12 min", "3 h 5 min", "2 d 4 h". */
export function formatAge(milliseconds: number): string {
  const seconds = Math.max(0, Math.floor(milliseconds / 1000))
  if (seconds < 60) {
    return `${seconds} s`
  }
  const minutes = Math.floor(seconds / 60)
  if (minutes < 60) {
    return `${minutes} min`
  }
  const hours = Math.floor(minutes / 60)
  if (hours < 24) {
    return minutes % 60 === 0 ? `${hours} h` : `${hours} h ${minutes % 60} min`
  }
  return `${Math.floor(hours / 24)} d ${hours % 24} h`
}

/** "10.0.0.5:22", or "[fd00::5]:22". */
export const endpoint = (address: string, port: number) => (address.includes(':') ? `[${address}]:${port}` : `${address}:${port}`)

/** "java (2222), sshd (1234)". */
export const programsText = (processes: MonitoredProcess[]) => processes.map((p) => `${p.name} (${p.pid})`).join(', ')

/** The connections as CSV, for Excel. */
export function connectionsCsv(rows: MonitoredConnection[], hostName: (address: string) => string | undefined): string {
  const header = ['Program', 'User', 'Direction', 'Protocol', 'Local', 'Remote', 'Remote host', 'Service', 'State', 'Recv-Q', 'Send-Q', 'First seen']
  const lines = rows.map((c) => [
    programsText(c.processes),
    c.user ?? '',
    c.direction === 'in' ? 'In' : 'Out',
    c.protocol.toUpperCase(),
    endpoint(c.localAddress, c.localPort),
    endpoint(c.remoteAddress, c.remotePort),
    hostName(c.remoteAddress) ?? '',
    c.service ?? '',
    c.state,
    String(c.receiveQueue),
    String(c.sendQueue),
    `${c.openAtStart ? 'before ' : ''}${c.firstSeenUtc}`,
  ])
  return [header, ...lines].map((cells) => cells.map(csvCell).join(',')).join('\r\n') + '\r\n'
}

/** The history as CSV. */
export function historyCsv(rows: HistoryEntry[], hostName: (address: string) => string | undefined): string {
  const header = ['Direction', 'Protocol', 'Remote', 'Remote host', 'Port', 'Service', 'Programs', 'Users', 'First seen', 'Last seen', 'Connections', 'Open now']
  const lines = rows.map((e) => [
    e.direction === 'in' ? 'In' : 'Out',
    e.protocol.toUpperCase(),
    e.remoteAddress,
    hostName(e.remoteAddress) ?? '',
    String(e.port),
    e.service ?? '',
    e.programs.join(', '),
    e.users.join(', '),
    `${e.openAtStart ? 'before ' : ''}${e.firstSeenUtc}`,
    e.lastSeenUtc,
    String(e.connections),
    String(e.openNow),
  ])
  return [header, ...lines].map((cells) => cells.map(csvCell).join(',')).join('\r\n') + '\r\n'
}

function csvCell(value: string): string {
  // A leading =, +, - or @ would be a formula in Excel.
  const safe = /^[=+\-@]/.test(value) ? `'${value}` : value
  return /[",\r\n]/.test(safe) ? `"${safe.replace(/"/g, '""')}"` : safe
}
