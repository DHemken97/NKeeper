import { effectiveTags, withInheritedTags } from './inheritance'
import { bareIp } from './interfaces'
import { inNetworks, parseNetworks, subnetOf } from './networks'
import { PROTOCOL_INFO, type Host, type HostTag } from './types'

/** Whether two hosts are at the same place, so an IP address there means the same machine. */
export type Place = 'same' | 'different' | 'unknown'

export interface Resolved {
  /** The host an address leads to; null when there is none, or it can't be told which of several. */
  host: Host | null
  /** When it's the address of one of the host's services, which, e.g. "iDRAC". */
  service: string | null
  /** For an address on the client's own network that no known host has: where that network is, so it isn't taken for another location's. */
  location: string | null
}

export interface HostLocator {
  /** @param address The address in question, to compare the gateways of that network. */
  compare: (a: Host, b: Host, address?: string | null) => Place
  /** The host `client` reaches at an address; null for a client that isn't a known host. */
  resolve: (client: Host | null, address: string) => Resolved
  /** Where a host is, e.g. "east / dc1"; null when it has no location tags, or none are set. */
  label: (host: Host) => string | null
}

/** Best first: a host's own address, then one of its other interfaces', then one of its services' (its iDRAC's). */
type Kind = 'main' | 'interface' | 'service'
const RANK: Record<Kind, number> = { main: 0, interface: 1, service: 2 }

interface Holder {
  host: Host
  kind: Kind
  service: string | null
  /** An inside address that has a NAT one: other networks can't reach the host on it. */
  insideOnly: boolean
}

interface Info {
  tags: HostTag[]
  gateways: Set<string>
}

/**
 * The start of MAC addresses that redundant gateways share by design, the same at every site (VRRP, HSRP,
 * GLBP, firewall clusters and the like). The server's HostLocations.cs has the same list.
 */
const SHARED_MACS = [
  '00:00:5E:00:01:', '00:00:5E:00:02:', '00:00:0C:07:AC:', '00:00:0C:9F:F', '00:05:73:A0:', '00:07:B4:', '00:09:0F:09:', 'E0:23:FF:FC:',
  '00:1B:17:00:01:', '00:1C:7F:00:', '00:1C:73:00:00:', '44:38:39:FF:', '44:39:39:FF:', '02:50:56:56:44:52',
]

const gatewayMac = (mac: string | null | undefined) => {
  const value = mac?.toUpperCase()
  return value && !SHARED_MACS.some((s) => value.startsWith(s)) ? value : null
}

const tagNames = (locationTags: string | null) => (locationTags ?? '').split(',').map((t) => t.trim().toLowerCase()).filter(Boolean)

/** The tags that say where a host is, its own or inherited, as a new host there would have them. */
export function locationTagsOf(host: Host, locationTags: string | null): HostTag[] {
  const names = tagNames(locationTags)
  return names.flatMap((name) => effectiveTags(host).filter((t) => t.name.toLowerCase() === name && t.value).map((t) => ({ name: t.name, value: t.value })))
}

/** Different when a tag both have differs; the same when every location tag either has is one both share. */
function compareTags(a: HostTag[], b: HostTag[]): Place {
  const values = (tags: HostTag[], name: string) => tags.filter((t) => t.name.toLowerCase() === name).map((t) => t.value!.toLowerCase())
  let shared = false
  let partial = false
  for (const name of new Set([...a, ...b].map((t) => t.name.toLowerCase()))) {
    const [x, y] = [values(a, name), values(b, name)]
    if (x.length === 0 || y.length === 0) {
      partial = true
    } else if (x.some((v) => y.includes(v))) {
      shared = true
    } else {
      return 'different'
    }
  }
  return shared && !partial ? 'same' : 'unknown'
}

/** Whether an address is in the network of an interface's address: a /24 (or /64) when its prefix isn't known. */
function sameNetwork(interfaceAddress: string, address: string): boolean {
  const text = interfaceAddress.includes('/') ? interfaceAddress : `${interfaceAddress}/${interfaceAddress.includes(':') ? 64 : 24}`
  const { networks } = parseNetworks(text)
  return networks.length > 0 && inNetworks(networks, address)
}

/**
 * Tells sites that use the same IP addresses apart. The tags chosen in Settings ▸ Limits say where a host is.
 * Where they don't, the MAC address of its network's gateway does: two networks can both have a 192.168.1.1,
 * but not (usually) the same router.
 */
export function createLocator(hosts: readonly Host[], locationTags: string | null): HostLocator {
  const usesTags = tagNames(locationTags).length > 0
  const infos = new Map<string, Info>()
  for (const host of usesTags ? withInheritedTags([...hosts]) : hosts) {
    infos.set(host.id, {
      tags: usesTags ? locationTagsOf(host, locationTags) : [],
      gateways: new Set((host.interfaces ?? []).map((i) => gatewayMac(i.gatewayMac)).filter((m) => m !== null)),
    })
  }
  const none: Info = { tags: [], gateways: new Set() }
  const info = (host: Host) => infos.get(host.id) ?? none
  const labelOf = (tags: HostTag[]) => (tags.length > 0 ? tags.map((t) => t.value).join(' / ') : null)

  // A host without location tags is where the hosts with its gateway are, if they agree.
  if (usesTags) {
    const byGateway = new Map<string, HostTag[][]>()
    for (const { tags, gateways } of infos.values()) {
      if (tags.length > 0) {
        gateways.forEach((g) => byGateway.set(g, [...(byGateway.get(g) ?? []), tags]))
      }
    }
    const inferred: [Info, HostTag[]][] = []
    for (const found of infos.values()) {
      const near = found.tags.length > 0 ? [] : [...found.gateways].flatMap((g) => byGateway.get(g) ?? [])
      if (near.length > 0 && near.every((t) => compareTags(t, near[0]) === 'same')) {
        inferred.push([found, near[0]])
      }
    }
    inferred.forEach(([found, tags]) => (found.tags = tags))
  }

  const holders = new Map<string, Holder[]>()
  const bySubnet = new Map<string, Set<Host>>()
  const hold = (address: string | null | undefined, holder: Holder) => {
    if (!address) {
      return
    }
    const key = bareIp(address)
    const list = holders.get(key) ?? []
    // Main addresses come first, so what's kept for a host is the best kind it has the address as.
    if (!list.some((h) => h.host === holder.host)) {
      holders.set(key, [...list, holder])
    }
  }
  for (const host of hosts) {
    const addresses = (host.interfaces ?? []).flatMap((i) => i.addresses)
    const natted = new Set(addresses.filter((a) => a.natAddress).map((a) => bareIp(a.address)))
    const outside = new Set(addresses.map((a) => a.natAddress).filter((a) => a !== null).map(bareIp))
    hold(host.ipAddress, { host, kind: 'main', service: null, insideOnly: !!host.ipAddress && natted.has(bareIp(host.ipAddress)) })
    addresses.forEach((a) => hold(a.natAddress, { host, kind: 'main', service: null, insideOnly: false }))
    addresses.forEach((a) => hold(a.address, { host, kind: 'interface', service: null, insideOnly: natted.has(bareIp(a.address)) }))
    host.services.forEach((s) => hold(s.address, { host, kind: 'service', service: PROTOCOL_INFO[s.protocol].label, insideOnly: false }))
    for (const inside of [host.ipAddress, ...addresses.map((a) => a.address)]) {
      const subnet = inside && !outside.has(bareIp(inside)) ? subnetOf(bareIp(inside)) : null
      if (subnet) {
        bySubnet.set(subnet, (bySubnet.get(subnet) ?? new Set()).add(host))
      }
    }
  }

  const gatewayAt = (host: Host, address: string) =>
    (host.interfaces ?? []).find((i) => gatewayMac(i.gatewayMac) && i.addresses.some((a) => sameNetwork(a.address, address)))

  const compare = (a: Host, b: Host, address: string | null = null): Place => {
    const [x, y] = [info(a), info(b)]
    const tags = compareTags(x.tags, y.tags)
    if (tags !== 'unknown') {
      return tags
    }
    if ([...x.gateways].some((g) => y.gateways.has(g))) {
      return 'same'
    }
    return address && gatewayAt(a, address) && gatewayAt(b, address) ? 'different' : 'unknown'
  }

  /** The one holder of the best kind there is; null when there are several, since any would be a guess. */
  const best = (list: Holder[]): Holder | null => {
    const top = Math.min(...list.map((h) => RANK[h.kind]))
    const first = list.filter((h) => RANK[h.kind] === top)
    return first.length === 1 ? first[0] : null
  }
  const found = (holder: Holder | null, location: string | null): Resolved =>
    holder ? { host: holder.host, service: holder.service, location: null } : { host: null, service: null, location }

  // Subnets that locations have one each of: hosts at different ones have the same address in it. Any other
  // may be shared, such as the network the sites' NAT addresses are in.
  const repeated = new Set<string>()
  for (const [address, list] of holders) {
    const subnet = subnetOf(address)
    if (subnet && list.some((a, i) => list.slice(i + 1).some((b) => compare(a.host, b.host, address) === 'different'))) {
      repeated.add(subnet)
    }
  }

  /** Whether an address is on the client's own network, or on one at its location that others have too. */
  const isLocal = (client: Host, address: string) => {
    const subnet = subnetOf(address) ?? ''
    return (
      (client.interfaces ?? []).some((i) => i.addresses.some((a) => sameNetwork(a.address, address))) ||
      (repeated.has(subnet) && [...(bySubnet.get(subnet) ?? [])].some((h) => h.id === client.id || compare(client, h) === 'same'))
    )
  }

  const find = (client: Host | null, address: string): Resolved => {
    const all = holders.get(bareIp(address)) ?? []
    if (!client) {
      return found(best(all), null)
    }
    const own = all.find((h) => h.host.id === client.id)
    if (own) {
      return found(own, null)
    }
    const placed = all.map((holder) => ({ holder, place: compare(client, holder.host, address) }))
    const at = (place: Place) => placed.filter((p) => p.place === place).map((p) => p.holder)
    const location = labelOf(info(client).tags)
    const local = isLocal(client, address)
    const here = at('same')
    if (here.length > 0) {
      return found(best(here), local ? location : null)
    }
    if (local) {
      // With location tags set, a host whose location isn't known may be anywhere; unless the client's isn't either.
      const maybe = at('unknown').filter((h) => !usesTags || (location === null && info(h.host).tags.length === 0))
      return found(best(maybe), location)
    }
    return found(best(placed.filter((p) => !(p.holder.insideOnly && p.place === 'different')).map((p) => p.holder)), null)
  }

  const cache = new Map<string, Resolved>()
  return {
    compare,
    label: (host) => labelOf(info(host).tags),
    resolve: (client, address) => {
      const key = `${client?.id ?? ''}>${address}`
      const known = cache.get(key) ?? find(client, address)
      cache.set(key, known)
      return known
    },
  }
}
