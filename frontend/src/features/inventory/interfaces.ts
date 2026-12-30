import { newInterfaceDraft } from './drafts'
import type { ScanProposal } from './scanProposals'
import type { Host, HostInterface } from './types'

/** What to call an interface: its name, else its network, else its MAC address. */
export function interfaceTitle(nic: HostInterface): string {
  return nic.name ?? nic.networkName ?? nic.macAddress ?? 'Interface'
}

/** The network names in use, for suggestions: each once, whatever its case. */
export function networkNames(hosts: Host[]): string[] {
  const names = new Map<string, string>()
  for (const name of hosts.flatMap((h) => (h.interfaces ?? []).map((i) => i.networkName))) {
    if (name && !names.has(name.toLowerCase())) {
      names.set(name.toLowerCase(), name)
    }
  }
  return [...names.values()].sort((a, b) => a.localeCompare(b, undefined, { numeric: true, sensitivity: 'base' }))
}

/** An address without its prefix length. */
export const bareIp = (address: string) => address.trim().split('/')[0].toLowerCase()

/**
 * Which of the host's interfaces each scanned one is: the one of that name, else the one with its MAC
 * address whose name the scan didn't find (renamed, or known only from the hypervisor). -1 for new ones.
 */
function match(current: HostInterface[], found: HostInterface[]): number[] {
  const taken = new Set<number>()
  const names = new Set(found.map((f) => f.name))
  const pick = (fits: (nic: HostInterface) => boolean) => {
    const index = current.findIndex((nic, i) => !taken.has(i) && fits(nic))
    if (index >= 0) {
      taken.add(index)
    }
    return index
  }
  const byName = found.map((f) => (f.name ? pick((nic) => nic.name === f.name) : -1))
  return found.map((f, i) => (byName[i] >= 0 || !f.macAddress ? byName[i] : pick((nic) => nic.macAddress === f.macAddress && !(nic.name && names.has(nic.name)))))
}

/**
 * An interface as a scan found it, keeping what only people (or the hypervisor) know: the network's name,
 * NAT addresses, a name someone gave it, and a VLAN the host itself can't see.
 */
function combine(current: HostInterface, found: HostInterface): HostInterface {
  return {
    name: current.name ?? found.name,
    macAddress: found.macAddress ?? current.macAddress,
    networkName: current.networkName,
    vlanId: found.vlanId ?? current.vlanId,
    addresses: found.addresses.map((a) => {
      const known = current.addresses.find((c) => bareIp(c.address) === bareIp(a.address))
      return { address: a.address, natAddress: known?.natAddress ?? a.natAddress }
    }),
    gatewayMac: found.gatewayMac ?? current.gatewayMac ?? null,
  }
}

const describe = (nic: HostInterface) =>
  [
    nic.addresses.map((a) => (a.natAddress ? `${a.address} (reached as ${a.natAddress})` : a.address)).join(', '),
    nic.vlanId ? `VLAN ${nic.vlanId}` : null,
    nic.networkName,
    nic.gatewayMac ? `gateway ${nic.gatewayMac}` : null,
  ]
    .filter(Boolean)
    .join(' · ')

/** The interfaces a scan would add to the host, or change. Ones it didn't find are left alone. */
export function interfaceProposals(host: Host, found: HostInterface[]): ScanProposal[] {
  const current = host.interfaces ?? []
  const matches = match(current, found)
  return found.flatMap((f, i): ScanProposal[] => {
    const index = matches[i]
    const existing = index >= 0 ? current[index] : null
    const next = existing ? combine(existing, f) : f
    if (existing && JSON.stringify(normal(existing)) === JSON.stringify(normal(next))) {
      return []
    }
    const gone = existing?.addresses.filter((c) => !next.addresses.some((a) => bareIp(a.address) === bareIp(c.address))) ?? []
    const replaces =
      gone.length > 0 ||
      (!!existing?.macAddress && existing.macAddress !== next.macAddress) ||
      (!!existing?.vlanId && existing.vlanId !== next.vlanId)
    return [
      {
        key: `interface-${f.name ?? f.macAddress ?? i}`,
        group: 'Network',
        label: interfaceTitle(next),
        detail: describe(next) + (existing && replaces ? ` (now ${describe(existing) || existing.macAddress})` : ''),
        checked: !replaces,
        apply: (draft) => {
          // The draft starts as the host is, so its interfaces are in the same order.
          if (index >= 0) {
            draft.interfaces[index] = newInterfaceDraft(next)
          } else {
            draft.interfaces.push(newInterfaceDraft(next))
          }
        },
      },
    ]
  })
}

/** For comparing: the same fields in the same order, whatever order the addresses came in. */
const normal = (nic: HostInterface) => [
  nic.name,
  nic.macAddress,
  nic.networkName,
  nic.vlanId ?? null,
  nic.gatewayMac ?? null,
  nic.addresses.map((a) => `${a.address.toLowerCase()} ${a.natAddress ?? ''}`).sort(),
]
