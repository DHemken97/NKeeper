import { effectiveTags, withInheritedTags } from '../inventory/inheritance'
import { createLocator, type HostLocator } from '../inventory/locations'
import { inNetworks, subnetOf, type Network } from '../inventory/networks'
import type { Host, HostConnection } from '../inventory/types'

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
  /** "h:<host id>", "ip:<address>", or "ip:<address>@<location>" for an address on one location's own network. */
  id: string
  hostId: string | null
  label: string
  address: string | null
  /** Where it is, when location tags are set (Settings ▸ Limits) and it has them. */
  location: string | null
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
export const addressNodeId = (address: string, location: string | null = null) => `ip:${address}${location ? `@${location}` : ''}`

/**
 * The map's graph from the recorded connections: each destination address becomes the NKeeper host with
 * that address (its own, a NAT one or its iDRAC's) as the client sees it (see locations.ts), or a node of its own. Connections older than `since` are left out, as are those to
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
  locator: HostLocator = createLocator(hosts, null),
): DependencyGraph {
  const isExcluded = (host: Host) =>
    excluded.has(hostNodeId(host.id)) ||
    (host.ipAddress !== null && (excluded.has(addressNodeId(host.ipAddress)) || excluded.has(addressNodeId(host.ipAddress, locator.label(host)))))
  const byId = new Map(hosts.map((h) => [h.id, h]))

  const nodes = new Map<string, DependencyNode>()
  const hostNode = (host: Host) => {
    const id = hostNodeId(host.id)
    if (!nodes.has(id)) {
      nodes.set(id, { id, hostId: host.id, label: host.name, address: host.ipAddress ?? host.hostname, location: locator.label(host) })
    }
    return id
  }

  const edges = new Map<string, DependencyEdge>()
  for (const c of connections) {
    const client = byId.get(c.hostId)
    if (!client || (since && new Date(c.lastSeenUtc) < since) || !inNetworks(networks, c.targetAddress)) {
      continue
    }
    const { host: target, service: alternate, location } = locator.resolve(client, c.targetAddress)
    const addressId = addressNodeId(c.targetAddress, location)
    if (isExcluded(client) || excluded.has(addressNodeId(c.targetAddress)) || excluded.has(addressId) || (target && isExcluded(target))) {
      continue
    }
    const from = hostNode(client)
    let to: string
    if (target) {
      to = hostNode(target)
    } else {
      to = addressId
      if (!nodes.has(to)) {
        nodes.set(to, { id: to, hostId: null, label: location ? `${c.targetAddress} (${location})` : c.targetAddress, address: c.targetAddress, location })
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
      via: alternate ? { label: alternate, address: c.targetAddress } : null,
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

const OUTSIDE = 'Not in NKeeper'

/** What says which group (box) a node goes in: the group's title. */
export function grouper(groupBy: GroupBy, hosts: Host[]): (node: DependencyNode) => string {
  // A VM's tags include those it inherits from its VM host, as in the host list.
  const byId = new Map(withInheritedTags(hosts).map((h) => [h.id, h]))
  const hypervisors = new Set(hosts.map((h) => h.hypervisorId).filter((id): id is string => id !== null))
  const tag = (h: Host | undefined, name: string) => (h ? effectiveTags(h) : []).find((t) => t.name.toLowerCase() === name.toLowerCase())?.value

  return (node) => {
    if (groupBy === 'subnet') {
      const subnet = subnetOf(node.address)
      // Two locations' 192.168.1.0/24 are two networks.
      return subnet ? (node.location ? `${subnet} · ${node.location}` : subnet) : 'No IPv4 address'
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
      to.hostId || to.location ? to.label : '',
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
