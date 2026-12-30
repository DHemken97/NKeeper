import { describe, expect, it } from 'vitest'
import { createLocator, locationTagsOf } from './locations'
import type { Host, HostInterface } from './types'

const nic = (address: string, extra: Partial<HostInterface> & { nat?: string } = {}): HostInterface => {
  const { nat, ...rest } = extra
  return { name: 'eth0', macAddress: null, networkName: null, vlanId: null, addresses: [{ address, natAddress: nat ?? null }], ...rest }
}

function host(id: string, ipAddress: string | null, extra: Partial<Host> & { site?: string } = {}): Host {
  const { site, ...rest } = extra
  return { id, name: id, ipAddress, isVirtualMachine: false, hypervisorId: null, services: [], tags: site ? [{ name: 'Site', value: site }] : [], ...rest } as unknown as Host
}

const names = (hosts: Host[], tags: string | null) => {
  const locator = createLocator(hosts, tags)
  return (client: string, address: string) => {
    const { host: found, location } = locator.resolve(hosts.find((h) => h.id === client)!, address)
    return found?.id ?? (location ? `? at ${location}` : '?')
  }
}

const [router1, router2] = ['AA:BB:CC:00:00:01', 'AA:BB:CC:00:00:02']

describe('which host an address leads to', () => {
  it('is the one at the client’s location, by tags its VMs inherit', () => {
    const hosts = [
      host('kvm-a', '10.0.0.1', { site: 'a' }),
      host('kvm-b', '10.0.0.2', { site: 'b' }),
      host('web-a', '192.168.1.5', { isVirtualMachine: true, hypervisorId: 'kvm-a' }),
      host('web-b', '192.168.1.5', { isVirtualMachine: true, hypervisorId: 'kvm-b' }),
      host('db-a', '192.168.1.9', { isVirtualMachine: true, hypervisorId: 'kvm-a' }),
      host('db-b', '192.168.1.9', { isVirtualMachine: true, hypervisorId: 'kvm-b' }),
      host('mail-b', '192.168.1.20', { isVirtualMachine: true, hypervisorId: 'kvm-b' }),
      host('stray', '192.168.1.30'),
    ]
    const at = names(hosts, 'site')

    expect([at('web-a', '192.168.1.9'), at('web-b', '192.168.1.9')]).toEqual(['db-a', 'db-b'])
    // Only site b has a host there, or one whose site isn't known: on site a's own network it's another machine.
    expect([at('web-a', '192.168.1.20'), at('web-a', '192.168.1.30')]).toEqual(['? at a', '? at a'])
    // Other addresses are the same everywhere, even in a subnet both sites have hosts in.
    expect(at('web-a', '10.0.0.2')).toBe('kvm-b')
    expect(at('web-a', '8.8.8.8')).toBe('?')
  })

  it('is reached through NAT from elsewhere, not on its inside address', () => {
    const hosts = [
      host('web-a', '10.5.1.5', { site: 'a', interfaces: [nic('192.168.1.5/24', { nat: '10.5.1.5' })] }),
      host('db-a', '10.5.1.9', { site: 'a', interfaces: [nic('192.168.1.9/24', { nat: '10.5.1.9' })] }),
      host('db-b', '10.6.1.9', { site: 'b', interfaces: [nic('192.168.1.9/24', { nat: '10.6.1.9' })] }),
      host('central', '10.0.0.5', { site: 'hq', interfaces: [nic('10.0.0.5/24')] }),
    ]
    const at = names(hosts, 'site')

    expect(at('web-a', '192.168.1.9')).toBe('db-a')
    expect([at('central', '10.5.1.9'), at('web-a', '10.6.1.9')]).toEqual(['db-a', 'db-b'])
    expect(at('central', '192.168.1.5')).toBe('?')
  })

  it('goes by the gateway’s MAC address where there are no tags', () => {
    const hosts = [
      host('web', '192.168.1.5', { interfaces: [nic('192.168.1.5/24', { gatewayMac: router1 })] }),
      host('db1', '192.168.1.9', { interfaces: [nic('192.168.1.9/24', { gatewayMac: router1 })] }),
      host('db2', '192.168.1.9', { interfaces: [nic('192.168.1.9/24', { gatewayMac: router2 })] }),
      host('app2', '192.168.1.7', { interfaces: [nic('192.168.1.7/24', { gatewayMac: router2 })] }),
    ]
    const at = names(hosts, null)
    expect([at('web', '192.168.1.9'), at('db2', '192.168.1.7'), at('web', '192.168.1.7')]).toEqual(['db1', 'app2', '?'])

    // A virtual router's MAC address is the same at every site.
    const vrrp = hosts.map((h) => ({ ...h, interfaces: h.interfaces!.map((i) => ({ ...i, gatewayMac: '00:00:5E:00:01:01' })) }))
    expect(names(vrrp, null)('web', '192.168.1.9')).toBe('?')
  })

  it('places an untagged host with the hosts that share its gateway', () => {
    const hosts = [
      host('web-a', '192.168.1.5', { site: 'a', interfaces: [nic('192.168.1.5/24', { gatewayMac: router1 })] }),
      host('new', '192.168.1.8', { interfaces: [nic('192.168.1.8/24', { gatewayMac: router1 })] }),
      host('db-a', '192.168.1.9', { site: 'a' }),
      host('db-b', '192.168.1.9', { site: 'b' }),
    ]
    expect(createLocator(hosts, 'site').label(hosts[1])).toBe('a')
    expect(names(hosts, 'site')('new', '192.168.1.9')).toBe('db-a')
  })

  it('is as before without any of that, but never a guess between several hosts', () => {
    const hosts = [
      host('web', '10.1.1.5'),
      host('db', '10.1.1.9', { services: [{ protocol: 'Idrac', port: 443, label: null, address: '10.1.1.90' }] as Host['services'] }),
      host('x1', '10.1.1.7'),
      host('x2', '10.1.1.7'),
      host('multi', '10.1.1.20', { interfaces: [nic('10.1.1.20/24'), nic('10.9.0.20/24', { name: 'eth1' })] }),
    ]
    for (const tags of [null, 'site']) {
      const at = names(hosts, tags)
      expect([at('web', '10.1.1.9'), at('web', '10.1.1.90'), at('web', '10.9.0.20'), at('web', '10.1.1.7')]).toEqual(['db', 'db', 'multi', '?'])
    }
    const locator = createLocator(hosts, null)
    expect(locator.resolve(hosts[0], '10.1.1.90').service).toBe('iDRAC')
    expect(locator.resolve(null, '10.1.1.9').host?.id).toBe('db')
  })
})

it('gives a new host the location tags of the one it was found from', () => {
  const found = { ...host('web', null, { site: 'a' }), inheritedTags: [{ name: 'datacenter', value: 'dc1', fromHostId: 'x', fromHostName: 'x' }] }
  expect(locationTagsOf(found, 'datacenter, site, room')).toEqual([{ name: 'datacenter', value: 'dc1' }, { name: 'Site', value: 'a' }])
  expect(locationTagsOf(found, null)).toEqual([])
})
