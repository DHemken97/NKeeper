import { render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider } from 'react-router'
import { describe, expect, it } from 'vitest'
import { routes } from '../../app/router'
import { antiforgeryRoute, jsonResponse, mockFetch } from '../../test/http'
import { AuthProvider } from '../auth/components/AuthProvider'
import { toCloneDraft, toHostDraft, toHostInput } from './drafts'
import { networkNames } from './interfaces'
import { scanProposals } from './scanProposals'
import { matchesSearch, parseSearch } from './search'
import type { Host, HostInterface, ScanFindings } from './types'

const admin = { id: 'u1', userName: 'admin', email: 'admin@example.com', roles: ['Administrator'], mustChangePassword: false }

const nic = (over: Partial<HostInterface>): HostInterface => ({ name: null, macAddress: null, networkName: null, vlanId: null, addresses: [], ...over })
const ip = (address: string, natAddress: string | null = null) => ({ address, natAddress })

const MAC = 'BC:24:11:00:00:01'

const web01: Host = {
  id: 'h-web01',
  name: 'web01',
  hostname: null,
  ipAddress: '10.5.1.5',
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
  interfaces: [
    nic({ name: 'eth0', macAddress: MAC, networkName: 'Office LAN', vlanId: 20, addresses: [ip('192.168.1.5/24', '10.5.1.5'), ip('192.168.1.6/24')] }),
    nic({ name: 'eth1', networkName: 'Storage', addresses: [ip('10.99.0.5')] }),
  ],
  tags: [],
  services: [],
  credentials: [],
  trustedKeys: [],
  createdAtUtc: '2026-10-01T00:00:00Z',
  updatedAtUtc: '2026-10-01T00:00:00Z',
  version: 3,
  canManage: true,
}

function renderAt(path: string, routesOverride: Parameters<typeof mockFetch>[0] = {}) {
  mockFetch({
    ...antiforgeryRoute,
    'GET /api/auth/me': () => jsonResponse(200, admin),
    'GET /api/hosts': () => jsonResponse(200, [web01]),
    ...routesOverride,
  })
  render(
    <AuthProvider>
      <RouterProvider router={createMemoryRouter(routes, { initialEntries: [path] })} />
    </AuthProvider>,
  )
  return userEvent.setup()
}

describe('network interfaces', () => {
  it('are shown with their network, VLAN and addresses', async () => {
    renderAt('/?host=h-web01')

    const details = await screen.findByRole('article', { name: 'web01' })
    const section = within(details).getByRole('heading', { name: /Network interfaces/ }).closest('section')!
    expect(within(section).getAllByRole('listitem').map((li) => li.textContent)).toEqual([
      `eth0Office LANVLAN 20${MAC}192.168.1.5/24 · reached as 10.5.1.5 (NAT)192.168.1.6/24`,
      'eth1Storage10.99.0.5',
    ])
  })

  it('are added with a network name and several IP addresses', { timeout: 20_000 }, async () => {
    let body: { interfaces: HostInterface[] } | undefined
    const user = renderAt('/?host=h-web01&edit=1', {
      'PUT /api/hosts/h-web01': (_url, init) => {
        body = JSON.parse(String(init.body))
        return jsonResponse(200, web01)
      },
    })

    await user.click(await screen.findByRole('button', { name: 'Add interface' }))
    await user.type(screen.getByLabelText('Name of interface 3'), 'eth2')
    await user.type(screen.getByLabelText('Network name of interface 3'), 'Backup')
    await user.type(screen.getByLabelText('VLAN of interface 3'), '9999')
    await user.type(screen.getByLabelText('IP address 1 of interface 3'), '172.16.0.5/16')
    await user.click(screen.getByRole('button', { name: 'Add IP address to interface 3' }))
    await user.type(screen.getByLabelText('IP address 2 of interface 3'), '172.16.0.6')
    await user.type(screen.getByLabelText('NAT address for IP address 2 of interface 3'), '10.5.2.6')
    await user.click(screen.getByRole('button', { name: 'Remove IP address 2 of interface 1' }))
    await user.click(screen.getByRole('button', { name: 'Remove interface 2' }))
    await user.click(screen.getByRole('button', { name: 'Save changes' }))

    expect(await screen.findByText('A VLAN is a number from 1 to 4094.')).toBeInTheDocument()
    expect(body).toBeUndefined()
    await user.clear(screen.getByLabelText('VLAN of interface 2'))
    await user.type(screen.getByLabelText('VLAN of interface 2'), '30')
    await user.click(screen.getByRole('button', { name: 'Save changes' }))

    await waitFor(() =>
      expect(body?.interfaces).toEqual([
        nic({ name: 'eth0', macAddress: MAC, networkName: 'Office LAN', vlanId: 20, addresses: [ip('192.168.1.5/24', '10.5.1.5')] }),
        nic({ name: 'eth2', networkName: 'Backup', vlanId: 30, addresses: [ip('172.16.0.5/16'), ip('172.16.0.6', '10.5.2.6')] }),
      ]),
    )
  })

  it('show the server’s errors on the right address', async () => {
    const user = renderAt('/?host=h-web01&edit=1', {
      'PUT /api/hosts/h-web01': () =>
        jsonResponse(400, { title: 'Invalid', errors: { 'Interfaces[0].Addresses[1].address': ['Enter a valid IP address, e.g. 10.0.0.5 or 10.0.0.5/24.'] } }),
    })

    await user.click(await screen.findByRole('button', { name: 'Save changes' }))

    expect(await screen.findByText(/Enter a valid IP address, e\.g\./)).toBeInTheDocument()
    expect(screen.getByLabelText('IP address 2 of interface 1')).toBeInvalid()
    expect(screen.getByLabelText('IP address 1 of interface 1')).toBeValid()
  })

  it('are found by address, MAC address, network and VLAN', () => {
    const finds = (query: string, host = web01) => matchesSearch(host, parseSearch(query))
    for (const query of ['192.168.1.6', 'ip:10.99.0.5', 'mac:bc2411', 'network:office', 'network:"office lan"', 'vlan:20', 'storage']) {
      expect(finds(query), query).toBe(true)
    }
    expect(finds('vlan:2')).toBe(false)
    expect(finds('network:guest')).toBe(false)
    // Tags people already use for this keep working.
    const tagged = { ...web01, interfaces: [], tags: [{ name: 'network', value: 'Guest' }, { name: 'vlan', value: 'vlan7' }] }
    expect(finds('network:guest', tagged)).toBe(true)
    expect(finds('vlan:7', tagged)).toBe(true)
  })

  it('suggest each network name once', () => {
    expect(networkNames([web01, { ...web01, interfaces: [nic({ networkName: 'office lan' }), nic({ networkName: 'DMZ' })] }])).toEqual(['DMZ', 'Office LAN', 'Storage'])
  })

  it('keep their networks but not their addresses in a clone', () => {
    expect(toHostInput(toCloneDraft(web01)).interfaces).toEqual([nic({ name: 'eth0', networkName: 'Office LAN', vlanId: 20 }), nic({ name: 'eth1', networkName: 'Storage' })])
  })
})

describe('a scan’s network interfaces', () => {
  const found = (interfaces: HostInterface[], over: Partial<ScanFindings> = {}): ScanFindings => ({
    hostname: null,
    ipAddress: '192.168.1.5',
    macAddress: null,
    operatingSystem: null,
    ports: [],
    isKvmHost: false,
    users: [],
    notes: [],
    virtualization: null,
    guests: [],
    neighbors: [],
    cpuCores: null,
    memoryMiB: null,
    serialNumber: null,
    interfaces,
    ...over,
  })
  const propose = (host: Host, interfaces: HostInterface[]) => scanProposals(host, found(interfaces), 22)
  const apply = (host: Host, interfaces: HostInterface[]) => {
    const draft = toHostDraft(host)
    propose(host, interfaces).forEach((p) => p.apply(draft))
    return toHostInput(draft).interfaces
  }

  it('are offered when new, and the NATed address isn’t offered as the one to connect to', () => {
    const eth0 = nic({ name: 'eth0', macAddress: MAC, addresses: [ip('192.168.1.5/24', '10.5.1.5')] })
    const bare = { ...web01, interfaces: [] }
    expect(propose(bare, [eth0]).map((p) => [p.group, p.label, p.detail, p.checked])).toEqual([
      ['Network', 'eth0', '192.168.1.5/24 (reached as 10.5.1.5)', true],
    ])
    expect(apply(bare, [eth0])).toEqual([eth0])
  })

  it('aren’t offered again, and keep the network name, NAT address and VLAN the host can’t see', () => {
    const seen = [
      nic({ name: 'eth0', macAddress: MAC, addresses: [ip('192.168.1.6/24'), ip('192.168.1.5/24')] }),
      nic({ name: 'eth1', addresses: [ip('10.99.0.5')] }),
    ]
    expect(propose(web01, seen).filter((p) => p.group === 'Network')).toEqual([])
  })

  it('fill gaps ticked, and replace addresses only when asked', () => {
    const more = propose(web01, [nic({ name: 'eth1', macAddress: 'BC:24:11:00:00:02', addresses: [ip('10.99.0.5/24')] })])[0]
    // The IP address proposal comes first: this scan saw no NAT.
    expect(more.key).toBe('ip')
    const [filled] = propose(web01, [nic({ name: 'eth1', macAddress: 'BC:24:11:00:00:02', addresses: [ip('10.99.0.5/24')] })]).filter((p) => p.group === 'Network')
    expect(filled.checked).toBe(true)
    const [moved] = propose(web01, [nic({ name: 'eth1', addresses: [ip('10.99.0.9/24')] })]).filter((p) => p.group === 'Network')
    expect(moved.checked).toBe(false)
    expect(moved.detail).toBe('10.99.0.9/24 · Storage (now 10.99.0.5 · Storage)')
  })

  it('name the ones a hypervisor found, and keep VLAN interfaces apart', () => {
    const host = { ...web01, interfaces: [nic({ macAddress: MAC, vlanId: 20 })] }
    const seen = [
      nic({ name: 'ens18', macAddress: MAC, addresses: [ip('192.168.1.5/24')] }),
      nic({ name: 'ens18.30', macAddress: MAC, vlanId: 30, addresses: [ip('192.168.30.5/24')] }),
    ]
    expect(apply(host, seen)).toEqual([{ ...seen[0], vlanId: 20 }, seen[1]])
  })
})
