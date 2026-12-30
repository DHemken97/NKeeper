import { effectiveTags, withInheritedTags } from '../inventory/inheritance'
import { PROTOCOL_INFO, type Host, type HostConnection } from '../inventory/types'

/** How the map groups hosts into boxes: by /24 subnet, by the VM host they run on, by Proxmox cluster, or by a tag's value. */
export type GroupBy = 'subnet' | 'vmHost' | 'cluster' | `tag:${string}`

/** A service (destination port and transport) connections use: one checkbox and one color on the map. */
export interface ServiceKind {
  /** "tcp/5432". */
  key: string
  port: number
  transport: 'tcp' | 'udp'
  name: string | null
  /** "PostgreSQL (5432/tcp)". */
  label: string
  /** How many connections use it. */
  count: number
  /** Its color slot (0–6, busiest first), or null for the rest, drawn as "Other". */
  slot: number | null
}

/** A box on the map: an NKeeper host, or an address that isn't one. */
export interface DependencyNode {
  /** "h:<host id>" or "ip:<address>". */
  id: string
  hostId: string | null
  label: string
  address: string | null
}

/** An arrow from the client to what it connects to. */
export interface DependencyEdge {
  id: string
  from: string
  to: string
  serviceKey: string
  port: number
  transport: 'tcp' | 'udp'
  service: string | null
  /** When it goes to another address of the host than its main one, that address and what it is, e.g. its iDRAC's. */
  via: { label: string; address: string } | null
  firstSeenUtc: string
  lastSeenUtc: string
  timesSeen: number
  /** Whether the other end also connects back (on any port): the two depend on each other. */
  mutual: boolean
}

export interface DependencyGraph {
  nodes: Map<string, DependencyNode>
  edges: DependencyEdge[]
  /** Busiest first. */
  services: ServiceKind[]
}

/** How many services get a color of their own; the rest share "Other". */
export const COLOR_SLOTS = 7

export const serviceKey = (transport: string, port: number) => `${transport}/${port}`

export function serviceLabel(name: string | null, port: number, transport: string): string {
  return name ? `${name} (${port}/${transport})` : `Port ${port}/${transport}`
}

export const hostNodeId = (hostId: string) => `h:${hostId}`
export const addressNodeId = (address: string) => `ip:${address}`

/**
 * The hosts' other addresses: those of services reached at an address of their own, such as an iDRAC. An
 * address that is a host's main one is that host's, and one that several hosts give is nobody's.
 */
function alternateAddresses(hosts: readonly Host[], main: ReadonlyMap<string, Host>): Map<string, { host: Host; label: string }> {
  const found = new Map<string, { host: Host; label: string } | null>()
  for (const host of hosts) {
    for (const { address, protocol } of host.services) {
      if (!address || main.has(address)) {
        continue
      }
      const other = found.get(address)
      if (other === undefined) {
        found.set(address, { host, label: PROTOCOL_INFO[protocol].label })
      } else if (other?.host !== host) {
        found.set(address, null)
      }
    }
  }
  return new Map([...found].filter((entry): entry is [string, { host: Host; label: string }] => entry[1] !== null))
}

/**
 * The map's graph from the recorded connections: each destination address becomes the NKeeper host with
 * that address (its own or its iDRAC's), or a node of its own. Connections older than `since` are left out, as are those to
 * addresses outside `networks` (when there are any), those from or to a node in `excluded`, and a host's
 * connections to itself. An excluded address stays excluded once a host has it. Services are numbered (for colors) over every connection, so hiding some later
 * never repaints the rest.
 */
export function buildDependencyGraph(
  hosts: Host[],
  connections: HostConnection[],
  since: Date | null = null,
  networks: readonly Network[] = [],
  excluded: ReadonlySet<string> = new Set(),
): DependencyGraph {
  const isExcluded = (host: Host) => excluded.has(hostNodeId(host.id)) || (host.ipAddress !== null && excluded.has(addressNodeId(host.ipAddress)))
  const byId = new Map(hosts.map((h) => [h.id, h]))
  const byAddress = new Map<string, Host>()
  for (const host of [...hosts].sort((a, b) => a.name.localeCompare(b.name))) {
    if (host.ipAddress && !byAddress.has(host.ipAddress)) {
      byAddress.set(host.ipAddress, host)
    }
  }

  const alternates = alternateAddresses(hosts, byAddress)

  const nodes = new Map<string, DependencyNode>()
  const hostNode = (host: Host) => {
    const id = hostNodeId(host.id)
    if (!nodes.has(id)) {
      nodes.set(id, { id, hostId: host.id, label: host.name, address: host.ipAddress ?? host.hostname })
    }
    return id
  }

  const edges = new Map<string, DependencyEdge>()
  for (const c of connections) {
    const client = byId.get(c.hostId)
    if (!client || (since && new Date(c.lastSeenUtc) < since) || !inNetworks(networks, c.targetAddress)) {
      continue
    }
    const alternate = alternates.get(c.targetAddress)
    const target = byAddress.get(c.targetAddress) ?? alternate?.host
    if (isExcluded(client) || excluded.has(addressNodeId(c.targetAddress)) || (target && isExcluded(target))) {
      continue
    }
    const from = hostNode(client)
    let to: string
    if (target) {
      to = hostNode(target)
    } else {
      to = addressNodeId(c.targetAddress)
      if (!nodes.has(to)) {
        nodes.set(to, { id: to, hostId: null, label: c.targetAddress, address: c.targetAddress })
      }
    }
    if (to === from) {
      continue
    }
    const key = serviceKey(c.transport, c.port)
    // The host and its iDRAC can both offer HTTPS: those are two connections.
    const id = `${from}>${to}>${key}${alternate ? `@${c.targetAddress}` : ''}`
    const existing = edges.get(id)
    // Two of a host's addresses can lead to the same node: keep one arrow, from the first sighting to the last.
    edges.set(id, {
      id,
      from,
      to,
      serviceKey: key,
      port: c.port,
      transport: c.transport,
      service: c.service,
      via: alternate ? { label: alternate.label, address: c.targetAddress } : null,
      firstSeenUtc: existing && existing.firstSeenUtc < c.firstSeenUtc ? existing.firstSeenUtc : c.firstSeenUtc,
      lastSeenUtc: existing && existing.lastSeenUtc > c.lastSeenUtc ? existing.lastSeenUtc : c.lastSeenUtc,
      timesSeen: (existing?.timesSeen ?? 0) + c.timesSeen,
      mutual: false,
    })
  }

  const pairs = new Set([...edges.values()].map((e) => `${e.from}>${e.to}`))
  const list = [...edges.values()].map((e) => ({ ...e, mutual: pairs.has(`${e.to}>${e.from}`) }))

  const counts = new Map<string, ServiceKind>()
  for (const e of list) {
    const kind = counts.get(e.serviceKey)
    if (kind) {
      kind.count++
    } else {
      counts.set(e.serviceKey, {
        key: e.serviceKey,
        port: e.port,
        transport: e.transport,
        name: e.service,
        label: serviceLabel(e.service, e.port, e.transport),
        count: 1,
        slot: null,
      })
    }
  }
  const services = [...counts.values()]
    .sort((a, b) => b.count - a.count || a.port - b.port || a.transport.localeCompare(b.transport))
    .map((s, index) => ({ ...s, slot: index < COLOR_SLOTS ? index : null }))

  return { nodes, edges: list, services }
}

/** A network in CIDR form, e.g. 10.0.0.0/8: its address as a number, and how many leading bits count. */
export interface Network {
  bits: 32 | 128
  base: bigint
  prefix: number
}

function parseIpv4(text: string): bigint | null {
  const parts = text.split('.')
  if (parts.length !== 4 || parts.some((p) => !/^\d{1,3}$/.test(p) || Number(p) > 255)) {
    return null
  }
  return parts.reduce((value, p) => (value << 8n) | BigInt(p), 0n)
}

function parseIpv6(text: string): bigint | null {
  if (!/^[0-9a-f:.]+$/i.test(text) || text.split('::').length > 2) {
    return null
  }
  // An IPv4 address at the end (::ffff:10.0.0.1) is its last two groups.
  let groups = text
  const lastColon = text.lastIndexOf(':')
  if (text.slice(lastColon + 1).includes('.')) {
    const v4 = parseIpv4(text.slice(lastColon + 1))
    if (v4 === null) {
      return null
    }
    groups = `${text.slice(0, lastColon + 1)}${(v4 >> 16n).toString(16)}:${(v4 & 0xffffn).toString(16)}`
  }
  const [head, tail] = groups.split('::')
  const split = (part: string | undefined) => (part ? part.split(':') : [])
  const [before, after] = [split(head), split(tail)]
  const missing = 8 - before.length - after.length
  if ((tail === undefined ? missing !== 0 : missing < 1) || [...before, ...after].some((g) => !/^[0-9a-f]{1,4}$/i.test(g))) {
    return null
  }
  return [...before, ...Array<string>(tail === undefined ? 0 : missing).fill('0'), ...after].reduce((value, g) => (value << 16n) | BigInt(`0x${g}`), 0n)
}

/** An address as a number, and whether it's IPv4 (32 bits) or IPv6 (128); IPv4-mapped IPv6 is IPv4. */
function parseAddress(text: string): { bits: 32 | 128; value: bigint } | null {
  const v4 = parseIpv4(text)
  if (v4 !== null) {
    return { bits: 32, value: v4 }
  }
  const v6 = text.includes(':') ? parseIpv6(text) : null
  if (v6 === null) {
    return null
  }
  return v6 >> 32n === 0xffffn ? { bits: 32, value: v6 & 0xffffffffn } : { bits: 128, value: v6 }
}

/**
 * Networks typed as CIDR ranges (or single addresses) separated by commas, spaces or new lines, e.g.
 * "10.0.0.0/8, 192.168.0.0/16". Entries that aren't networks come back in `invalid`.
 */
export function parseNetworks(text: string): { networks: Network[]; invalid: string[] } {
  const networks: Network[] = []
  const invalid: string[] = []
  for (const entry of text.split(/[\s,;]+/).filter(Boolean)) {
    const [addressText, prefixText, ...rest] = entry.split('/')
    const address = parseAddress(addressText)
    const prefix = prefixText === undefined ? address?.bits : /^\d{1,3}$/.test(prefixText) ? Number(prefixText) : NaN
    if (!address || rest.length > 0 || prefix === undefined || !(prefix >= 0 && prefix <= address.bits)) {
      invalid.push(entry)
      continue
    }
    networks.push({ bits: address.bits, base: address.value, prefix })
  }
  return { networks, invalid }
}

/** Whether an address is in one of the networks: always, when there are none. */
export function inNetworks(networks: readonly Network[], address: string): boolean {
  if (networks.length === 0) {
    return true
  }
  const parsed = parseAddress(address)
  if (!parsed) {
    return false
  }
  return networks.some((n) => {
    const shift = BigInt(n.bits - n.prefix)
    return n.bits === parsed.bits && parsed.value >> shift === n.base >> shift
  })
}

/** "10.1.2.0/24" for an IPv4 address; null otherwise. */
export function subnetOf(address: string | null): string | null {
  const match = address?.match(/^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.\d{1,3}$/)
  return match ? `${match[1]}.${match[2]}.${match[3]}.0/24` : null
}

const OUTSIDE = 'Not in NKeeper'

/** What says which group (box) a node goes in: the group's title. */
export function grouper(groupBy: GroupBy, hosts: Host[]): (node: DependencyNode) => string {
  // A VM's tags include those it inherits from its VM host, as in the host list.
  const byId = new Map(withInheritedTags(hosts).map((h) => [h.id, h]))
  const hypervisors = new Set(hosts.map((h) => h.hypervisorId).filter((id): id is string => id !== null))
  const tag = (h: Host | undefined, name: string) => (h ? effectiveTags(h) : []).find((t) => t.name.toLowerCase() === name.toLowerCase())?.value

  return (node) => {
    if (groupBy === 'subnet') {
      return subnetOf(node.address) ?? 'No IPv4 address'
    }
    const host = node.hostId ? byId.get(node.hostId) : undefined
    if (!host) {
      return OUTSIDE
    }
    const hypervisor = host.hypervisorId ? byId.get(host.hypervisorId) : undefined
    if (groupBy === 'vmHost') {
      // A VM host goes in with its VMs.
      return hypervisor ? `VM host ${hypervisor.name}` : hypervisors.has(host.id) ? `VM host ${host.name}` : 'Not a VM'
    }
    if (groupBy === 'cluster') {
      const cluster = tag(host, 'cluster') ?? tag(hypervisor, 'cluster')
      return cluster ? `Cluster ${cluster}` : 'No cluster'
    }
    const name = groupBy.slice('tag:'.length)
    const value = tag(host, name)
    return value ? `${name}: ${value}` : `No ${name}`
  }
}

export interface PlacedNode extends DependencyNode {
  x: number
  y: number
  group: string
}

export interface PlacedGroup {
  label: string
  x: number
  y: number
  width: number
  height: number
}

export interface MapLayout {
  nodes: Map<string, PlacedNode>
  groups: PlacedGroup[]
  width: number
  height: number
}

export const NODE_WIDTH = 168
export const NODE_HEIGHT = 44
const GAP_X = 28
const GAP_Y = 22
const PAD = 16
const HEADER = 30
const GROUP_GAP = 48

/**
 * A 2D layout: each group is a box with its nodes in a grid (the most connected first), and the boxes
 * are packed in rows no wider than `maxRowWidth` (the space there is), biggest first. Deterministic, so
 * the map doesn't jump around between reloads.
 */
export function layoutMap(
  nodes: DependencyNode[],
  edges: DependencyEdge[],
  group: (node: DependencyNode) => string,
  maxRowWidth = 1400,
): MapLayout {
  const maxColumns = Math.max(1, Math.floor((maxRowWidth - PAD * 2 + GAP_X) / (NODE_WIDTH + GAP_X)))
  const degree = new Map<string, number>()
  for (const e of edges) {
    degree.set(e.from, (degree.get(e.from) ?? 0) + 1)
    degree.set(e.to, (degree.get(e.to) ?? 0) + 1)
  }

  const members = new Map<string, DependencyNode[]>()
  for (const node of nodes) {
    const key = group(node)
    members.set(key, [...(members.get(key) ?? []), node])
  }

  const boxes = [...members.entries()]
    .map(([label, list]) => {
      const sorted = [...list].sort((a, b) => (degree.get(b.id) ?? 0) - (degree.get(a.id) ?? 0) || a.label.localeCompare(b.label))
      const columns = Math.max(1, Math.min(sorted.length, maxColumns, Math.ceil(Math.sqrt(sorted.length * 1.5))))
      const rows = Math.ceil(sorted.length / columns)
      return {
        label,
        nodes: sorted,
        columns,
        width: PAD * 2 + columns * NODE_WIDTH + (columns - 1) * GAP_X,
        height: HEADER + PAD + rows * NODE_HEIGHT + (rows - 1) * GAP_Y + PAD,
      }
    })
    .sort((a, b) => b.nodes.length - a.nodes.length || a.label.localeCompare(b.label))

  const placed = new Map<string, PlacedNode>()
  const groups: PlacedGroup[] = []
  let x = 0
  let y = 0
  let rowHeight = 0
  let width = 0
  for (const box of boxes) {
    if (x > 0 && x + box.width > maxRowWidth) {
      x = 0
      y += rowHeight + GROUP_GAP
      rowHeight = 0
    }
    groups.push({ label: box.label, x, y, width: box.width, height: box.height })
    box.nodes.forEach((node, index) => {
      const column = index % box.columns
      const row = Math.floor(index / box.columns)
      placed.set(node.id, {
        ...node,
        group: box.label,
        x: x + PAD + column * (NODE_WIDTH + GAP_X),
        y: y + HEADER + PAD + row * (NODE_HEIGHT + GAP_Y),
      })
    })
    x += box.width + GROUP_GAP
    rowHeight = Math.max(rowHeight, box.height)
    width = Math.max(width, x - GROUP_GAP)
  }

  return { nodes: placed, groups, width, height: y + rowHeight }
}

/**
 * Everything that depends on `nodeId`, directly or through others: what could be affected if it went
 * down. Follows the arrows backwards (from servers to their clients).
 */
export function dependentsOf(nodeId: string, edges: DependencyEdge[]): Set<string> {
  const clients = new Map<string, string[]>()
  for (const e of edges) {
    clients.set(e.to, [...(clients.get(e.to) ?? []), e.from])
  }
  const found = new Set<string>()
  const queue = [nodeId]
  for (let current = queue.shift(); current !== undefined; current = queue.shift()) {
    for (const client of clients.get(current) ?? []) {
      if (client !== nodeId && !found.has(client)) {
        found.add(client)
        queue.push(client)
      }
    }
  }
  return found
}

/** Where an arrow from a's center to b's center leaves a's box (and, swapped, enters b's). */
export function boxEdgePoint(from: { x: number; y: number }, to: { x: number; y: number }): { x: number; y: number } {
  const [cx, cy] = [from.x + NODE_WIDTH / 2, from.y + NODE_HEIGHT / 2]
  const [dx, dy] = [to.x + NODE_WIDTH / 2 - cx, to.y + NODE_HEIGHT / 2 - cy]
  if (dx === 0 && dy === 0) {
    return { x: cx, y: cy }
  }
  const scale = Math.min(dx === 0 ? Infinity : NODE_WIDTH / 2 / Math.abs(dx), dy === 0 ? Infinity : NODE_HEIGHT / 2 / Math.abs(dy))
  return { x: cx + dx * scale, y: cy + dy * scale }
}

const csvCell = (value: string | number) => {
  const text = String(value)
  return /[",\r\n]/.test(text) ? `"${text.replaceAll('"', '""')}"` : text
}

/** The shown connections as a spreadsheet: one row per arrow. */
export function connectionsCsv(edges: DependencyEdge[], nodes: Map<string, DependencyNode>): string {
  const rows = [['From', 'From address', 'To', 'To address', 'Port', 'Transport', 'Service', 'First seen (UTC)', 'Last seen (UTC)', 'Times seen', 'Both ways']]
  for (const e of edges) {
    const [from, to] = [nodes.get(e.from)!, nodes.get(e.to)!]
    rows.push([
      from.label,
      from.address ?? '',
      to.hostId ? to.label : '',
      e.via?.address ?? to.address ?? '',
      String(e.port),
      e.transport,
      e.service ?? '',
      e.firstSeenUtc,
      e.lastSeenUtc,
      String(e.timesSeen),
      e.mutual ? 'yes' : 'no',
    ])
  }
  return rows.map((row) => row.map(csvCell).join(',')).join('\r\n') + '\r\n'
}
