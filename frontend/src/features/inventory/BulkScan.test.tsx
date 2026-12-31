import { render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider } from 'react-router'
import { describe, expect, it } from 'vitest'
import { routes } from '../../app/router'
import { antiforgeryRoute, jsonResponse, mockFetch } from '../../test/http'
import { AuthProvider } from '../auth/components/AuthProvider'
import type { Host, ScanFindings, ScannedGuest } from './types'

const adminUser = { id: 'u1', userName: 'admin', email: 'admin@example.com', roles: ['Administrator'] }

function makeHost(name: string, overrides: Partial<Host> = {}): Host {
  return {
    id: `h-${name}`,
    name,
    hostname: null,
    ipAddress: '10.0.0.1',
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
    services: [{ protocol: 'Ssh', port: null, label: null, rdpSecurity: null }],
    credentials: [{ id: `c-${name}`, label: null, username: 'root', domain: null, notes: null, hasPassword: true, hasPrivateKey: false }],
    trustedKeys: [],
    canManage: true,
    createdAtUtc: '2026-10-01T12:00:00Z',
    updatedAtUtc: '2026-10-01T12:00:00Z',
    version: 2,
    ...overrides,
  }
}

const web1 = makeHost('web1')
const web2 = makeHost('web2')
const noLogin = makeHost('nologin', { credentials: [{ id: 'c-x', label: null, username: 'ops', domain: null, notes: null, hasPassword: false, hasPrivateKey: false }] })

const rpc = { protocol: 'Rpc' as const, port: null, label: null, rdpSecurity: null }
const ssh = { protocol: 'Ssh' as const, port: null, label: null, rdpSecurity: null }
const win1 = makeHost('win1', {
  services: [rpc],
  credentials: [{ id: 'c-win1', label: null, username: 'admin', domain: 'CORP', notes: null, hasPassword: true, hasPrivateKey: false }],
})
const mixed = makeHost('mixed', {
  services: [rpc, ssh],
  credentials: [{ id: 'c-mixed', label: null, username: 'root', domain: null, notes: null, hasPassword: false, hasPrivateKey: true }],
})
const windowsHosts = [mixed, web1, win1]

const bodyFor = (scans: { hostId: string; body: Record<string, unknown> }[], hostId: string) => scans.find((s) => s.hostId === hostId)?.body

const findings = (mac: string): ScanFindings => ({
  hostname: null,
  ipAddress: null,
  macAddress: mac,
  operatingSystem: 'Debian GNU/Linux 12 (bookworm)',
  ports: [],
  isKvmHost: false,
  cpuCores: null,
  memoryMiB: null,
  serialNumber: null,
  users: [],
  notes: [],
  virtualization: null,
  guests: [],
  neighbors: [],
})

function renderWorkspace(scan: (hostId: string, body: Record<string, unknown>, signal?: AbortSignal | null) => Response | Promise<Response>, hosts: Host[] = [noLogin, web1, web2], { listHosts }: { listHosts?: () => Response | Promise<Response> } = {}) {
  const scans: { hostId: string; body: Record<string, unknown> }[] = []
  const saved: Record<string, Record<string, unknown>> = {}
  mockFetch({
    ...antiforgeryRoute,
    'GET /api/auth/me': () => jsonResponse(200, adminUser),
    'GET /api/hosts': () => listHosts?.() ?? jsonResponse(200, hosts),
    ...Object.fromEntries(hosts.map((h) => [`POST /api/hosts/${h.id}/scan/internal`, (_url: string, init: RequestInit) => record(h.id, init)])),
    'PUT /api/hosts/h-web1': (_url, init) => save('h-web1', init),
    'PUT /api/hosts/h-web2': (_url, init) => save('h-web2', init),
  })
  function record(hostId: string, init: RequestInit) {
    const body = JSON.parse(String(init.body)) as Record<string, unknown>
    scans.push({ hostId, body })
    return scan(hostId, body, init.signal)
  }
  function save(hostId: string, init: RequestInit) {
    saved[hostId] = JSON.parse(String(init.body)) as Record<string, unknown>
    return jsonResponse(200, { ...[web1, web2].find((h) => h.id === hostId), name: `${hostId.slice(2)}-scanned`, version: 3 })
  }
  render(
    <AuthProvider>
      <RouterProvider router={createMemoryRouter(routes, { initialEntries: ['/'] })} />
    </AuthProvider>,
  )
  return { scans, saved, user: userEvent.setup() }
}

/** Selects the hosts from `first` to `last` in the tree and opens the bulk internal scan. */
async function scanAll(user: ReturnType<typeof userEvent.setup>, first = 'nologin', last = 'web2') {
  await user.click(await screen.findByRole('button', { name: new RegExp(`^${first}`) }))
  await user.keyboard('{Shift>}')
  await user.click(screen.getByRole('button', { name: new RegExp(`^${last}`) }))
  await user.keyboard('{/Shift}')
  const panel = await screen.findByRole('form', { name: '3 hosts selected' })
  await user.click(within(panel).getByRole('button', { name: 'Internal scan…' }))
  return screen.findByRole('dialog', { name: 'Internal scan of 3 hosts' })
}

describe('bulk internal scans', () => {
  it('scan each host with its saved login, skip unknown host keys, and apply the chosen findings together', async () => {
    const { scans, saved, user } = renderWorkspace((hostId) =>
      hostId === 'h-web2'
        ? jsonResponse(200, { status: 'trustRequired', findings: null, hostKey: { algorithm: 'ssh-ed25519', fingerprint: 'new-key' } })
        : jsonResponse(200, { status: 'ready', findings: findings('AA:BB:CC:00:00:01'), hostKey: null }),
    )

    const setup = await scanAll(user)
    // The host whose only login has no password can't be scanned with saved logins.
    await user.click(within(setup).getByRole('button', { name: 'Scan 2 hosts' }))

    const review = await screen.findByRole('dialog', { name: 'Scanned 1 of 3 hosts' })
    const notScanned = within(review).getByRole('region', { name: 'Not scanned' })
    expect(within(notScanned).getByText(/No saved SSH or RPC login/)).toBeInTheDocument()
    expect(within(notScanned).getByText(/SSH host key isn’t trusted yet/)).toBeInTheDocument()
    expect(scans.map((s) => s.hostId).sort()).toEqual(['h-web1', 'h-web2'])
    expect(scans.find((s) => s.hostId === 'h-web1')!.body).toEqual({ serviceIndex: 0, credentialId: 'c-web1', connectionCaptureSeconds: 20, installIpmitool: false })

    const web1Findings = within(review).getByRole('group', { name: 'web1' })
    expect(within(web1Findings).getByRole('checkbox', { name: 'MAC address' })).toBeChecked()
    await user.click(within(review).getByRole('button', { name: 'Apply 2 changes' }))

    await waitFor(() => expect(saved['h-web1']).toMatchObject({ macAddress: 'AA:BB:CC:00:00:01', tags: [{ name: 'os', value: 'Debian GNU/Linux 12 (bookworm)' }] }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
  })

  it('show every host the findings changed at once, then what the server has', async () => {
    let lists = 0
    let answer: (response: Response) => void = () => undefined
    const { user } = renderWorkspace(() => jsonResponse(200, { status: 'ready', findings: findings('AA:BB:CC:00:00:01'), hostKey: null }), undefined, {
      // The first list loads; the one after the scan waits, so the saved hosts are what's on screen.
      listHosts: () => (++lists === 1 ? jsonResponse(200, [noLogin, web1, web2]) : new Promise<Response>((resolve) => (answer = resolve))),
    })
    const setup = await scanAll(user)
    await user.click(within(setup).getByRole('button', { name: 'Scan 2 hosts' }))
    const review = await screen.findByRole('dialog', { name: 'Scanned 2 of 3 hosts' })
    await user.click(within(review).getByRole('button', { name: /^Apply/ }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    const tree = screen.getByRole('complementary')
    expect(within(tree).getByRole('button', { name: /^web1-scanned/ })).toBeInTheDocument()
    expect(within(tree).getByRole('button', { name: /^web2-scanned/ })).toBeInTheDocument()

    await waitFor(() => expect(lists).toBe(2))
    answer(jsonResponse(200, [noLogin, web1, web2, makeHost('added-elsewhere')]))
    expect(await within(tree).findByRole('button', { name: /^added-elsewhere/ })).toBeInTheDocument()
  })

  it('refresh the host list when closed without applying anything', async () => {
    let lists = 0
    const { user } = renderWorkspace(() => jsonResponse(200, { status: 'ready', findings: findings('AA:BB:CC:00:00:01'), hostKey: null }), undefined, {
      listHosts: () => jsonResponse(200, ++lists === 1 ? [noLogin, web1, web2] : [noLogin, web1, web2, makeHost('added-elsewhere')]),
    })
    const setup = await scanAll(user)
    await user.click(within(setup).getByRole('button', { name: 'Scan 2 hosts' }))
    const review = await screen.findByRole('dialog', { name: 'Scanned 2 of 3 hosts' })
    await user.click(within(review).getByRole('button', { name: 'Cancel' }))
    expect(await screen.findByRole('button', { name: /^added-elsewhere/ })).toBeInTheDocument()
  })

  it('stop the hosts being scanned, and start no more, when stopped', async () => {
    const signals: AbortSignal[] = []
    const { scans, user } = renderWorkspace(
      (_hostId, _body, signal) =>
        new Promise((_resolve, reject) => {
          signals.push(signal!)
          signal!.addEventListener('abort', () => reject(new DOMException('Aborted', 'AbortError')))
        }),
      Array.from({ length: 8 }, (_, i) => makeHost(`web${i + 1}`)),
    )

    await user.click(await screen.findByRole('button', { name: /^web1/ }))
    await user.keyboard('{Shift>}')
    await user.click(screen.getByRole('button', { name: /^web8/ }))
    await user.keyboard('{/Shift}')
    await user.click(within(await screen.findByRole('form', { name: '8 hosts selected' })).getByRole('button', { name: 'Internal scan…' }))
    await user.click(await screen.findByRole('button', { name: 'Scan 8 hosts' }))
    // Not over HTTP/2 here: some of the browser's connections are left for the rest of NKeeper.
    await waitFor(() => expect(scans).toHaveLength(3))

    await user.click(screen.getByRole('button', { name: 'Stop' }))

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(signals.map((s) => s.aborted)).toEqual([true, true, true])
    await new Promise((resolve) => setTimeout(resolve, 50))
    expect(scans).toHaveLength(3)
  })

  it('can trust new host keys, and log in to every host with one login', async () => {
    const { scans, user } = renderWorkspace((_hostId, body) =>
      body.trustFingerprint === undefined
        ? jsonResponse(200, { status: 'trustRequired', findings: null, hostKey: { algorithm: 'ssh-ed25519', fingerprint: 'fp' } })
        : jsonResponse(200, { status: 'ready', findings: findings('AA:BB:CC:00:00:02'), hostKey: null }),
    )

    const setup = await scanAll(user)
    await user.click(within(setup).getByRole('radio', { name: /One login for all/ }))
    await user.type(within(setup).getByLabelText('Username'), 'admin')
    await user.type(within(setup).getByLabelText('Password'), 's3cret')
    await user.click(within(setup).getByRole('checkbox', { name: /Trust new SSH host keys/ }))
    await user.click(within(setup).getByRole('button', { name: 'Scan 3 hosts' }))

    expect(await screen.findByRole('dialog', { name: 'Scanned 3 of 3 hosts' })).toBeInTheDocument()
    expect(scans).toHaveLength(6)
    expect(scans.filter((s) => s.body.trustFingerprint === 'fp').map((s) => s.body)).toContainEqual({
      serviceIndex: 0,
      username: 'admin',
      password: 's3cret',
      connectionCaptureSeconds: 20,
      installIpmitool: false,
      trustFingerprint: 'fp',
    })
  })

  it('leave a host that VMs on two hypervisors both match unticked, and can select every VM at once', async () => {
    const vm = (hostId: string, overrides: Partial<ScannedGuest>): ScannedGuest => ({
      platform: 'libvirt',
      virtualMachineId: `libvirt:${hostId}`,
      name: 'zproxy',
      state: 'running',
      node: null,
      onScannedHost: true,
      macAddresses: [],
      addresses: [],
      guestHostId: null,
      guestHostName: null,
      matchedBy: null,
      hypervisorHostId: hostId,
      hypervisorHostName: hostId.slice(2),
      linkProposed: false,
      cpuCores: null,
      memoryMiB: null,
      note: null,
      newHost: null,
      namesake: null,
      ...overrides,
    })
    const { user } = renderWorkspace((hostId) =>
      jsonResponse(200, {
        status: 'ready',
        findings: {
          ...findings('AA:BB:CC:00:00:01'),
          guests: [
            vm(hostId, { guestHostId: 'h-zproxy', guestHostName: 'zproxy', matchedBy: 'name', linkProposed: true, note: 'Not linked yet.' }),
            vm(hostId, {
              virtualMachineId: `libvirt:${hostId}-db`,
              name: `db-${hostId}`,
              namesake: '“db” has its name but a different MAC address, so it’s taken to be another VM.',
              newHost: { name: `db-${hostId}`, hostname: `db-${hostId}`, ipAddress: null, macAddress: null, description: '' },
            }),
          ],
        },
        hostKey: null,
      }),
    )

    const setup = await scanAll(user)
    await user.click(within(setup).getByRole('button', { name: 'Scan 2 hosts' }))
    const review = await screen.findByRole('dialog', { name: 'Scanned 2 of 3 hosts' })

    const vms = within(review).getByRole('group', { name: 'Virtual machines' })
    const links = within(vms).getAllByRole('checkbox')
    links.forEach((c) => expect(c).not.toBeChecked())
    expect(within(vms).getAllByText(/more than one hypervisor match it/)).toHaveLength(2)
    await user.click(within(vms).getByRole('button', { name: 'Select all 2' }))
    links.forEach((c) => expect(c).toBeChecked())
    expect(within(vms).getByRole('button', { name: 'Select none' })).toBeInTheDocument()

    const add = within(review).getByRole('group', { name: 'Add to NKeeper' })
    expect(within(add).getAllByText(/different MAC address/)).toHaveLength(2)
    await user.click(within(add).getByRole('button', { name: 'Select all 2' }))
    within(add).getAllByRole('checkbox').forEach((c) => expect(c).toBeChecked())
  })

  it('scans Windows hosts over RPC with their saved logins, as Tasks ▸ Scan does', async () => {
    const { scans, user } = renderWorkspace(() => jsonResponse(200, { status: 'ready', findings: findings('AA:BB:CC:00:00:03'), hostKey: null }), windowsHosts)

    const setup = await scanAll(user, 'mixed', 'win1')
    await user.click(within(setup).getByRole('button', { name: 'Scan 3 hosts' }))

    await screen.findByRole('dialog', { name: /^Scanned/ })
    expect(bodyFor(scans, 'h-win1')).toEqual({ serviceIndex: 0, credentialId: 'c-win1' })
    // Its only login is an SSH key, which RPC can't use: it's scanned over SSH instead.
    expect(bodyFor(scans, 'h-mixed')).toEqual({ serviceIndex: 1, credentialId: 'c-mixed', connectionCaptureSeconds: 20, installIpmitool: false })
    expect(bodyFor(scans, 'h-web1')).toEqual({ serviceIndex: 0, credentialId: 'c-web1', connectionCaptureSeconds: 20, installIpmitool: false })
  })

  it('leaves Remote Desktop out until it is ticked, and uses it only for hosts with no SSH or RPC', async () => {
    const rdp = { protocol: 'Rdp' as const, port: null, label: null, rdpSecurity: null }
    const desktopOnly = makeHost('desk', { services: [rdp] })
    const both = makeHost('both', { services: [rdp, ssh] })
    const { scans, user } = renderWorkspace(() => jsonResponse(200, { status: 'ready', findings: findings('AA:BB:CC:00:00:05'), hostKey: null }), [
      both,
      desktopOnly,
      web1,
    ])

    const setup = await scanAll(user, 'both', 'web1')
    expect(within(setup).getByRole('checkbox', { name: /^Remote Desktop/ })).not.toBeChecked()
    expect(within(setup).getByRole('checkbox', { name: /^SSH/ })).toBeChecked()
    expect(within(setup).getByRole('button', { name: 'Scan 2 hosts' })).toBeInTheDocument()

    await user.click(within(setup).getByRole('checkbox', { name: /^Remote Desktop/ }))
    await user.click(within(setup).getByRole('button', { name: 'Scan 3 hosts' }))

    await screen.findByRole('dialog', { name: /^Scanned/ })
    expect(bodyFor(scans, 'h-desk')).toEqual({ serviceIndex: 0, credentialId: 'c-desk' })
    // Its SSH service comes after the desktop one, but SSH is used.
    expect(bodyFor(scans, 'h-both')).toEqual({ serviceIndex: 1, credentialId: 'c-both', connectionCaptureSeconds: 20, installIpmitool: false })
    expect(bodyFor(scans, 'h-web1')).toEqual({ serviceIndex: 0, credentialId: 'c-web1', connectionCaptureSeconds: 20, installIpmitool: false })
  })

  it('gives one login’s domain only to hosts scanned over RPC', async () => {
    const { scans, user } = renderWorkspace(() => jsonResponse(200, { status: 'ready', findings: findings('AA:BB:CC:00:00:04'), hostKey: null }), windowsHosts)

    const setup = await scanAll(user, 'mixed', 'win1')
    await user.click(within(setup).getByRole('radio', { name: /One login for all/ }))
    await user.type(within(setup).getByLabelText('Username'), 'admin')
    await user.type(within(setup).getByLabelText('Password'), 's3cret')
    await user.type(within(setup).getByLabelText('Domain (RPC and RDP only, optional)'), 'CORP')
    await user.click(within(setup).getByRole('button', { name: 'Scan 3 hosts' }))

    await screen.findByRole('dialog', { name: /^Scanned/ })
    expect(bodyFor(scans, 'h-win1')).toEqual({ serviceIndex: 0, username: 'admin', password: 's3cret', domain: 'CORP' })
    expect(bodyFor(scans, 'h-mixed')).toEqual({ serviceIndex: 0, username: 'admin', password: 's3cret', domain: 'CORP' })
    expect(bodyFor(scans, 'h-web1')).toEqual({ serviceIndex: 0, username: 'admin', password: 's3cret', connectionCaptureSeconds: 20, installIpmitool: false })
  })

  it('watches new connections for as long as chosen, and installs ipmitool if asked, on SSH scans only', async () => {
    const { scans, user } = renderWorkspace(() => jsonResponse(200, { status: 'ready', findings: findings('AA:BB:CC:00:00:03'), hostKey: null }), windowsHosts)

    const setup = await scanAll(user, 'mixed', 'win1')
    await user.selectOptions(within(setup).getByRole('combobox', { name: 'Watch new outgoing connections for' }), '2 minutes')
    await user.click(within(setup).getByRole('checkbox', { name: /Install ipmitool/ }))
    await user.click(within(setup).getByRole('button', { name: 'Scan 3 hosts' }))

    await screen.findByRole('dialog', { name: /^Scanned/ })
    expect(bodyFor(scans, 'h-web1')).toEqual({ serviceIndex: 0, credentialId: 'c-web1', connectionCaptureSeconds: 120, installIpmitool: true })
    expect(bodyFor(scans, 'h-win1')).toEqual({ serviceIndex: 0, credentialId: 'c-win1' })
  })
})
