import { cleanup, render, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider } from 'react-router'
import { afterEach, describe, expect, it } from 'vitest'
import { routes } from '../../app/router'
import { antiforgeryRoute, jsonResponse, mockFetch } from '../../test/http'
import { AuthProvider } from '../auth/components/AuthProvider'
import { DEFAULT_LIMITS, setInventoryLimits } from '../inventory/limits'
import { createLocator } from '../inventory/locations'
import { inNetworks, parseNetworks } from '../inventory/networks'
import type { Host, HostConnection } from '../inventory/types'
import {
  boxEdgePoint,
  buildDependencyGraph,
  connectionsCsv,
  dependentsOf,
  grouper,
  layoutMap,
  NODE_HEIGHT,
  NODE_WIDTH,
} from './dependencyMap'

const user = { id: 'u1', userName: 'bob', email: 'bob@example.com', roles: [], mustChangePassword: false }

function host(id: string, name: string, ipAddress: string, extra: Partial<Host> = {}): Host {
  return {
    id,
    name,
    hostname: null,
    ipAddress,
    macAddress: null,
    description: null,
    isVirtualMachine: false,
    hypervisorId: null,
    virtualMachineId: null,
    hypervisorSeenAtUtc: null,
    cpuCores: null,
    memoryMiB: null,
    serialNumber: null,
    jumpHostId: null,
    jumpCredentialId: null,
    zabbixHostId: null,
    tags: [],
    services: [],
    credentials: [],
    trustedKeys: [],
    createdAtUtc: '2026-10-01T00:00:00Z',
    updatedAtUtc: '2026-10-01T00:00:00Z',
    version: 1,
    canManage: true,
    ...extra,
  }
}

function connection(hostId: string, targetAddress: string, port: number, service: string | null, extra: Partial<HostConnection> = {}): HostConnection {
  return {
    hostId,
    targetAddress,
    port,
    transport: 'tcp',
    service,
    firstSeenUtc: '2026-12-01T00:00:00Z',
    lastSeenUtc: '2026-12-10T00:00:00Z',
    timesSeen: 3,
    ...extra,
  }
}

const tag = (name: string, value: string) => ({ name, value, inheritable: true })

const hosts = [
  host('pve1', 'pve1', '10.0.0.11', { tags: [tag('cluster', 'lab')] }),
  host('web', 'web01', '10.1.1.5', { isVirtualMachine: true, hypervisorId: 'pve1' }),
  host('app', 'app01', '10.1.1.6', { isVirtualMachine: true, hypervisorId: 'pve1' }),
  host('db', 'db01', '10.1.2.9', { tags: [tag('vlan', '20')] }),
]

const connections = [
  connection('web', '10.1.1.6', 8080, 'HTTP (alternate)'),
  connection('app', '10.1.2.9', 5432, 'PostgreSQL'),
  connection('app', '10.1.1.53', 53, 'DNS', { transport: 'udp' }),
  connection('db', '10.1.1.6', 9100, null, { lastSeenUtc: '2026-10-01T00:00:00Z' }),
  connection('app', '10.1.1.6', 22, 'SSH'), // to itself: left out
]

describe('dependency graph', () => {
  it('turns connections into arrows between hosts, and addresses NKeeper doesn’t have into nodes of their own', () => {
    const graph = buildDependencyGraph(hosts, connections)

    expect(graph.edges.map((e) => `${e.from} ${e.to} ${e.serviceKey}`).sort()).toEqual([
      'h:app h:db tcp/5432',
      'h:app ip:10.1.1.53 udp/53',
      'h:db h:app tcp/9100',
      'h:web h:app tcp/8080',
    ])
    expect(graph.nodes.get('ip:10.1.1.53')).toMatchObject({ hostId: null, label: '10.1.1.53' })
    // app01 and db01 connect to each other.
    expect(graph.edges.filter((e) => e.mutual).map((e) => e.serviceKey).sort()).toEqual(['tcp/5432', 'tcp/9100'])
    expect(graph.services.map((s) => [s.label, s.slot])).toEqual([
      ['DNS (53/udp)', 0],
      ['PostgreSQL (5432/tcp)', 1],
      ['HTTP (alternate) (8080/tcp)', 2],
      ['Port 9100/tcp', 3],
    ])
  })

  it('keeps locations with the same addresses apart', () => {
    const at = (id: string, site: string, ip: string) => host(id, id, ip, { tags: [tag('site', site)] })
    const sites = [at('web-a', 'a', '192.168.1.5'), at('db-a', 'a', '192.168.1.9'), at('web-b', 'b', '192.168.1.5'), at('db-b', 'b', '192.168.1.9')]
    const seen = ['web-a', 'web-b'].flatMap((id) => [connection(id, '192.168.1.9', 5432, 'PostgreSQL'), connection(id, '192.168.1.1', 53, 'DNS')])
    const locator = createLocator(sites, 'site')
    const graph = (excluded: string[] = []) => buildDependencyGraph(sites, seen, null, [], new Set(excluded), locator)

    expect(graph().edges.map((e) => `${e.from} ${e.to}`).sort()).toEqual(['h:web-a h:db-a', 'h:web-a ip:192.168.1.1@a', 'h:web-b h:db-b', 'h:web-b ip:192.168.1.1@b'])
    expect(graph().nodes.get('ip:192.168.1.1@b')).toMatchObject({ label: '192.168.1.1 (b)', address: '192.168.1.1' })
    const group = grouper('subnet', sites)
    expect(new Set([...graph().nodes.values()].map(group))).toEqual(new Set(['192.168.1.0/24 · a', '192.168.1.0/24 · b']))
    expect(graph(['ip:192.168.1.1@a']).edges.map((e) => e.to)).toEqual(['h:db-a', 'h:db-b', 'ip:192.168.1.1@b'])
    expect(graph(['ip:192.168.1.1']).edges.map((e) => e.to)).toEqual(['h:db-a', 'h:db-b'])
  })

  it('leaves out connections not seen since the chosen time', () => {
    const graph = buildDependencyGraph(hosts, connections, new Date('2026-11-01T00:00:00Z'))

    expect(graph.edges.some((e) => e.serviceKey === 'tcp/9100')).toBe(false)
    expect(graph.edges.find((e) => e.serviceKey === 'tcp/5432')!.mutual).toBe(false)
  })

  it('leaves out connections to addresses outside the chosen networks', () => {
    const graph = buildDependencyGraph(hosts, connections, null, parseNetworks('10.1.2.0/24').networks)

    expect(graph.edges.map((e) => `${e.from} ${e.to} ${e.serviceKey}`)).toEqual(['h:app h:db tcp/5432'])
    expect(graph.services.map((s) => s.key)).toEqual(['tcp/5432'])
  })

  it('groups by subnet, VM host, cluster or tag', () => {
    const graph = buildDependencyGraph(hosts, connections)
    const groups = (by: Parameters<typeof grouper>[0]) => {
      const group = grouper(by, hosts)
      return Object.fromEntries([...graph.nodes.values()].map((n) => [n.label, group(n)]))
    }

    expect(groups('subnet')).toEqual({ web01: '10.1.1.0/24', app01: '10.1.1.0/24', db01: '10.1.2.0/24', '10.1.1.53': '10.1.1.0/24' })
    expect(groups('vmHost')).toMatchObject({ web01: 'VM host pve1', app01: 'VM host pve1', db01: 'Not a VM', '10.1.1.53': 'Not in NKeeper' })
    expect(groups('cluster')).toMatchObject({ web01: 'Cluster lab', db01: 'No cluster' })
    expect(groups('tag:vlan')).toMatchObject({ web01: 'No vlan', db01: 'vlan: 20' })
  })

  it('lays groups out without overlapping, each node inside its group', () => {
    const graph = buildDependencyGraph(hosts, connections)
    const layout = layoutMap([...graph.nodes.values()], graph.edges, grouper('subnet', hosts))

    expect(layout.groups.map((g) => g.label)).toEqual(['10.1.1.0/24', '10.1.2.0/24'])
    const [a, b] = layout.groups
    expect(a.x + a.width <= b.x || b.x + b.width <= a.x || a.y + a.height <= b.y || b.y + b.height <= a.y).toBe(true)
    for (const node of layout.nodes.values()) {
      const g = layout.groups.find((x) => x.label === node.group)!
      expect(node.x).toBeGreaterThanOrEqual(g.x)
      expect(node.x + NODE_WIDTH).toBeLessThanOrEqual(g.x + g.width)
      expect(node.y + NODE_HEIGHT).toBeLessThanOrEqual(g.y + g.height)
    }
  })

  it('finds everything a host’s failure could reach, through other hosts too', () => {
    const graph = buildDependencyGraph(hosts, connections)

    // web01 uses app01, which uses db01: if db01 goes down, both could be affected.
    expect([...dependentsOf('h:db', graph.edges)].sort()).toEqual(['h:app', 'h:web'])
    expect([...dependentsOf('h:web', graph.edges)]).toEqual([])
  })

  it('starts and ends arrows on the boxes’ edges', () => {
    expect(boxEdgePoint({ x: 0, y: 0 }, { x: 400, y: 0 })).toEqual({ x: NODE_WIDTH, y: NODE_HEIGHT / 2 })
    expect(boxEdgePoint({ x: 0, y: 0 }, { x: 0, y: 300 })).toEqual({ x: NODE_WIDTH / 2, y: NODE_HEIGHT })
  })

  it('exports the connections as a spreadsheet', () => {
    const graph = buildDependencyGraph(hosts, connections)
    const rows = connectionsCsv(graph.edges.filter((e) => e.serviceKey === 'tcp/5432'), graph.nodes).trimEnd().split('\r\n')

    expect(rows).toEqual([
      'From,From address,To,To address,Port,Transport,Service,First seen (UTC),Last seen (UTC),Times seen,Both ways',
      'app01,10.1.1.6,db01,10.1.2.9,5432,tcp,PostgreSQL,2026-12-01T00:00:00Z,2026-12-10T00:00:00Z,3,yes',
    ])
  })
})

describe('a host’s other addresses', () => {
  const idrac = (address: string) => ({ protocol: 'Idrac' as const, port: null, label: null, address })
  const edges = (list: Host[], recorded: HostConnection[], excluded: string[] = []) =>
    buildDependencyGraph(list, recorded, null, [], new Set(excluded)).edges.map((e) => `${e.from} ${e.to} ${e.via ? `${e.via.label} ${e.via.address}` : '-'}`).sort()
  const servers = [hosts[2], host('srv', 'srv01', '10.1.3.1', { services: [idrac('10.9.9.1')] })]
  const recorded = [connection('app', '10.1.3.1', 443, 'HTTPS'), connection('app', '10.9.9.1', 443, 'HTTPS')]

  it('are the host’s: its iDRAC isn’t a box of its own, and stays a connection of its own', () => {
    expect(edges(servers, recorded)).toEqual(['h:app h:srv -', 'h:app h:srv iDRAC 10.9.9.1'])

    const graph = buildDependencyGraph(servers, recorded)
    expect([...graph.nodes.keys()].sort()).toEqual(['h:app', 'h:srv'])
    expect(connectionsCsv(graph.edges.filter((e) => e.via), graph.nodes)).toContain('app01,10.1.1.6,srv01,10.9.9.1,443,tcp,HTTPS')
  })

  it('go with an excluded host, or can be excluded alone', () => {
    expect(edges(servers, recorded, ['h:srv'])).toEqual([])
    expect(edges(servers, recorded, ['ip:10.9.9.1'])).toEqual(['h:app h:srv -'])
  })

  it('aren’t guessed: a main address wins, and one that two hosts give is neither’s', () => {
    expect(edges([...servers, host('other', 'other01', '10.9.9.1')], [recorded[1]])).toEqual(['h:app h:other -'])
    expect(edges([...servers, host('srv2', 'srv02', '10.1.3.2', { services: [idrac('10.9.9.1')] })], [recorded[1]])).toEqual(['h:app ip:10.9.9.1 -'])
  })
})

describe('excluded nodes', () => {
  it('leaves out every connection from or to them, also an excluded address a host has since been added for', () => {
    const edges = (...ids: string[]) =>
      buildDependencyGraph(hosts, connections, null, [], new Set(ids)).edges.map((e) => `${e.from} ${e.to}`).sort()

    expect(edges('h:db')).toEqual(['h:app ip:10.1.1.53', 'h:web h:app'])
    expect(edges('ip:10.1.1.53')).toEqual(['h:app h:db', 'h:db h:app', 'h:web h:app'])
    expect(edges('ip:10.1.2.9')).toEqual(edges('h:db'))
    expect(edges('h:app')).toEqual([])
  })
})

describe('networks', () => {
  it('reads CIDR ranges and single addresses, IPv4 and IPv6, and names what isn’t one', () => {
    const { networks, invalid } = parseNetworks('10.0.0.0/8, 192.168.1.7\nfd00::/8; 10.0.0.0/33 internet 10.0.0/8 ::1/129')

    expect(networks.map((n) => `${n.bits}/${n.prefix}`)).toEqual(['32/8', '32/32', '128/8'])
    expect(invalid).toEqual(['10.0.0.0/33', 'internet', '10.0.0/8', '::1/129'])
    expect(parseNetworks('  ')).toEqual({ networks: [], invalid: [] })
  })

  it('says whether an address is in one of them, and lets everything through without any', () => {
    const { networks } = parseNetworks('10.0.0.0/8, 192.168.1.7, fd00::/8, 0.0.0.0/0x')

    expect(inNetworks(networks, '10.250.1.2')).toBe(true)
    expect(inNetworks(networks, '::ffff:10.0.0.1')).toBe(true)
    expect(inNetworks(networks, '192.168.1.7')).toBe(true)
    expect(inNetworks(networks, '192.168.1.8')).toBe(false)
    expect(inNetworks(networks, 'fd12:3456::1')).toBe(true)
    expect(inNetworks(networks, '2001:db8::1')).toBe(false)
    expect(inNetworks(networks, '8.8.8.8')).toBe(false)
    expect(inNetworks(parseNetworks('0.0.0.0/0').networks, '8.8.8.8')).toBe(true)
    expect(inNetworks([], '8.8.8.8')).toBe(true)
  })
})

describe('dependency map report', () => {
  afterEach(() => {
    setInventoryLimits(DEFAULT_LIMITS)
    localStorage.clear()
  })

  function renderMap() {
    mockFetch({
      ...antiforgeryRoute,
      'GET /api/auth/me': () => jsonResponse(200, user),
      'GET /api/hosts': () => jsonResponse(200, hosts),
      'GET /api/connections': () => jsonResponse(200, connections),
    })
    const router = createMemoryRouter(routes, { initialEntries: ['/reports/dependencies'] })
    render(
      <AuthProvider>
        <RouterProvider router={router} />
      </AuthProvider>,
    )
    return userEvent.setup()
  }

  it('draws hosts and connections, and hides a service’s arrows when its box is unchecked', async () => {
    const person = renderMap()

    expect(await screen.findByRole('button', { name: 'db01, 10.1.2.9' })).toBeInTheDocument()
    expect(screen.getByText(/4 of 4 connections shown/)).toBeInTheDocument()

    await person.click(screen.getByRole('checkbox', { name: 'PostgreSQL (5432/tcp) · 1' }))
    expect(screen.getByText(/3 of 4 connections shown/)).toBeInTheDocument()

    await person.click(screen.getByRole('button', { name: 'None' }))
    expect(screen.queryByRole('button', { name: 'db01, 10.1.2.9' })).not.toBeInTheDocument()
    await person.click(screen.getByRole('button', { name: 'All' }))
    expect(screen.getByText(/4 of 4 connections shown/)).toBeInTheDocument()
  })

  it('shows what a selected host depends on, what uses it, and what its failure could reach', async () => {
    const person = renderMap()

    await person.click(await screen.findByRole('button', { name: 'db01, 10.1.2.9' }))

    const details = screen.getByRole('region', { name: 'Details of db01' })
    expect(within(details).getByText('Depends on (1)')).toBeInTheDocument()
    expect(within(details).getByText('Used by (1)')).toBeInTheDocument()
    expect(within(details).getByText(/2 hosts could be affected, directly or through others: app01, web01/)).toBeInTheDocument()
  })

  it('shows only connections to the networks typed, and says which entries aren’t networks', async () => {
    const person = renderMap()

    const field = await screen.findByRole('textbox', { name: 'Networks' })
    expect(field).toHaveValue('')
    expect(await screen.findByText(/4 of 4 connections shown/)).toBeInTheDocument()

    await person.type(field, '10.1.2.0/24, internet')
    expect(screen.getByText(/1 of 1 connections shown/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: '10.1.1.53, not in NKeeper' })).not.toBeInTheDocument()
    expect(screen.getByText(/Not networks, so ignored: internet\./)).toBeInTheDocument()

    await person.click(screen.getByRole('button', { name: 'All networks' }))
    expect(field).toHaveValue('')
    expect(screen.getByText(/4 of 4 connections shown/)).toBeInTheDocument()
  })

  it('starts from the networks scans record, so ones recorded before they were set are left out too', async () => {
    setInventoryLimits({ ...DEFAULT_LIMITS, connectionNetworks: '10.1.2.0/24' })
    const person = renderMap()

    const field = await screen.findByRole('textbox', { name: 'Networks' })
    expect(field).toHaveValue('10.1.2.0/24')
    expect(await screen.findByText(/1 of 1 connections shown/)).toBeInTheDocument()

    await person.clear(field)
    expect(screen.getByText(/4 of 4 connections shown/)).toBeInTheDocument()
    await person.click(screen.getByRole('button', { name: 'Recorded networks' }))
    expect(field).toHaveValue('10.1.2.0/24')
  })

  it('excludes a right-clicked host, remembers it, and shows it again from the list', async () => {
    const person = renderMap()

    await person.pointer({ keys: '[MouseRight]', target: await screen.findByRole('button', { name: 'db01, 10.1.2.9' }) })
    await person.click(screen.getByRole('menuitem', { name: 'Exclude from the map' }))
    expect(screen.queryByRole('button', { name: 'db01, 10.1.2.9' })).not.toBeInTheDocument()
    expect(screen.getByText(/2 of 2 connections shown/)).toBeInTheDocument()

    // Still excluded when the page is opened again.
    cleanup()
    renderMap()
    const list = await screen.findByRole('group', { name: 'Excluded from the map' })
    expect(within(list).getByText('db01')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'db01, 10.1.2.9' })).not.toBeInTheDocument()

    await person.click(within(list).getByRole('button', { name: 'Show db01 again' }))
    expect(screen.getByRole('button', { name: 'db01, 10.1.2.9' })).toBeInTheDocument()
    expect(screen.queryByRole('group', { name: 'Excluded from the map' })).not.toBeInTheDocument()
  })

  it('clears every filter and exclusion at once', async () => {
    const person = renderMap()

    await person.click(await screen.findByRole('button', { name: 'app01, 10.1.1.6' }))
    const clear = screen.getByRole('button', { name: 'Clear all filters' })
    expect(clear).toBeDisabled()
    await person.click(screen.getByRole('checkbox', { name: 'PostgreSQL (5432/tcp) · 1' }))
    await person.click(screen.getByRole('checkbox', { name: 'Addresses not in NKeeper' }))
    await person.type(screen.getByRole('textbox', { name: 'Networks' }), '10.1.1.0/24')
    await person.click(within(screen.getByRole('region', { name: 'Details of app01' })).getByRole('button', { name: 'Exclude from the map' }))
    expect(screen.getByText(/Nothing left to show/)).toBeInTheDocument()

    await person.click(clear)
    expect(screen.getByText(/4 of 4 connections shown/)).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: 'Networks' })).toHaveValue('')
    expect(screen.getByRole('checkbox', { name: 'Addresses not in NKeeper' })).toBeChecked()
    expect(clear).toBeDisabled()
    expect(localStorage.getItem('nkeeper.dependencyMap.excluded')).toBeNull()
  })

  it('hides addresses that aren’t in NKeeper on request', async () => {
    const person = renderMap()

    expect(await screen.findByRole('button', { name: '10.1.1.53, not in NKeeper' })).toBeInTheDocument()
    await person.click(screen.getByRole('checkbox', { name: 'Addresses not in NKeeper' }))
    expect(screen.queryByRole('button', { name: '10.1.1.53, not in NKeeper' })).not.toBeInTheDocument()
  })
})
