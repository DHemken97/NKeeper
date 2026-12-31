import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider } from 'react-router'
import { describe, expect, it } from 'vitest'
import { routes } from '../../app/router'
import { antiforgeryRoute, jsonResponse, mockFetch } from '../../test/http'
import { AuthProvider } from '../auth/components/AuthProvider'
import { toHostDraft } from './drafts'
import { scanProposals } from './scanProposals'
import type { Host, ScanFindings } from './types'

const adminUser = { id: 'u1', userName: 'admin', email: 'admin@example.com', roles: ['Administrator'] }

const web01: Host = {
  id: 'h-web01',
  name: 'web01',
  hostname: null,
  ipAddress: '10.0.0.30',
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
  tags: [{ name: 'site', value: 'DC-A' }],
  services: [{ protocol: 'Ssh', port: null, label: null, rdpSecurity: null }],
  credentials: [{ id: 'c-ops', label: null, username: 'ops', domain: null, notes: null, hasPassword: true, hasPrivateKey: false }],
  trustedKeys: [],
  canManage: true,
  createdAtUtc: '2026-10-01T12:00:00Z',
  updatedAtUtc: '2026-10-01T12:00:00Z',
  version: 7,
}

const findings: ScanFindings = {
  hostname: 'web01.corp.example',
  ipAddress: '10.0.0.30',
  macAddress: 'BC:24:11:AA:BB:CC',
  operatingSystem: 'Ubuntu 24.04.1 LTS',
  ports: [
    { port: 22, name: 'SSH', protocol: 'Ssh' },
    { port: 443, name: 'HTTPS', protocol: 'Https' },
    { port: 3306, name: 'MySQL / MariaDB', protocol: null },
  ],
  isKvmHost: false,
  cpuCores: null,
  memoryMiB: null,
  serialNumber: null,
  users: [
    { username: 'root', uid: 0, fullName: 'root', shell: '/bin/bash' },
    { username: 'ops', uid: 1000, fullName: null, shell: '/bin/bash' },
    { username: 'dana', uid: 1001, fullName: 'Dana Admin', shell: '/bin/bash' },
  ],
  notes: ['libvirt was not found.'],
  virtualization: null,
  guests: [],
  neighbors: [],
}

function renderWorkspace(routesOverride: Parameters<typeof mockFetch>[0], hosts: Host[] = [web01]) {
  const fetchMock = mockFetch({
    ...antiforgeryRoute,
    'GET /api/auth/me': () => jsonResponse(200, adminUser),
    'GET /api/hosts': () => jsonResponse(200, hosts),
    ...routesOverride,
  })
  render(
    <AuthProvider>
      <RouterProvider router={createMemoryRouter(routes, { initialEntries: ['/'] })} />
    </AuthProvider>,
  )
  return { fetchMock, user: userEvent.setup() }
}

async function openMenu(user: ReturnType<typeof userEvent.setup>, ...path: string[]) {
  fireEvent.contextMenu(await screen.findByRole('button', { name: /web01/ }))
  for (const item of path.slice(0, -1)) {
    await user.hover(screen.getByRole('menuitem', { name: new RegExp(`^${item}`) }))
  }
  await user.click(screen.getByRole('menuitem', { name: new RegExp(`^${path[path.length - 1]}`) }))
}

describe('scan proposals', () => {
  it('suggests only what the host lacks, and doesn’t assume root', () => {
    const proposals = scanProposals(web01, findings, 22)

    expect(proposals.map((p) => [p.key, p.checked])).toEqual([
      ['hostname', true],
      ['mac', true],
      ['os', true],
      ['service-Https-443', true],
      ['user-root', false],
      ['user-dana', true],
    ])
  })

  it('offers replacing values unchecked, and a KVM service for hypervisors', () => {
    const host = { ...web01, hostname: 'old.example', macAddress: 'AA:AA:AA:AA:AA:AA', tags: [{ name: 'os', value: 'Ubuntu 22.04' }] }
    const proposals = scanProposals(host, { ...findings, isKvmHost: true, users: [] }, 2222)

    expect(proposals.find((p) => p.key === 'hostname')).toMatchObject({ checked: false, detail: 'web01.corp.example (now old.example)' })
    expect(proposals.find((p) => p.key === 'mac')?.checked).toBe(false)
    expect(proposals.find((p) => p.key === 'os')).toMatchObject({ checked: true, detail: 'os: Ubuntu 24.04.1 LTS (now Ubuntu 22.04)' })
    expect(proposals.find((p) => p.key === 'service-Kvm-2222')).toBeDefined()
  })
})

describe('SQL Server instances found by a scan', () => {
  it('offers each instance as an MS SQL service with its instance and port, unless the host has it', () => {
    const sqlFindings: ScanFindings = {
      ...findings,
      ports: [
        { port: 22, name: 'SSH', protocol: 'Ssh' },
        { port: 1433, name: 'SQL Server (default instance)', protocol: 'Ssms', instance: null },
        { port: 49712, name: 'SQL Server (SQLEXPRESS)', protocol: 'Ssms', instance: 'SQLEXPRESS' },
        { port: 14330, name: 'SQL Server (REPORTING)', protocol: 'Ssms', instance: 'REPORTING' },
      ],
      users: [],
    }
    // The host already has REPORTING, without a port (found by the SQL Server Browser).
    const host = { ...web01, services: [...web01.services, { protocol: 'Ssms' as const, port: null, label: null, instance: 'reporting' }] }

    const proposals = scanProposals(host, sqlFindings, 22).filter((p) => p.group === 'Services')

    expect(proposals.map((p) => [p.label, p.detail])).toEqual([
      ['MS SQL', 'port 1433 · SQL Server (default instance)'],
      ['MS SQL · SQLEXPRESS', 'port 49712 · SQL Server (SQLEXPRESS)'],
    ])
    const draft = toHostDraft(host)
    proposals.forEach((p) => p.apply(draft))
    expect(draft.services.slice(-2).map((s) => [s.protocol, s.port, s.instance])).toEqual([
      ['Ssms', '', ''],
      ['Ssms', '49712', 'SQLEXPRESS'],
    ])
  })
})

describe('users found by a scan', () => {
  const many = (count: number): ScanFindings => ({
    ...findings,
    ports: [],
    users: Array.from({ length: count }, (_, i) => ({ username: `user${i}`, uid: 1000 + i, fullName: null, shell: '/bin/bash' })),
  })
  const ticked = (f: ScanFindings, upTo?: number) =>
    scanProposals(web01, f, 22, upTo)
      .filter((p) => p.group === 'Logins')
      .map((p) => p.checked)

  it('ticks them when there are no more than the limit, and leaves them all unticked past it', () => {
    expect(ticked(many(10))).toEqual(Array(10).fill(true))
    expect(ticked(many(11))).toEqual(Array(11).fill(false))
    expect(ticked(many(3), 2)).toEqual([false, false, false])
    expect(ticked(many(3), 0)).toEqual([false, false, false])
  })
})

describe('Oracle databases found by a scan', () => {
  it('offers each database an internal scan named, ready to add, unless the host has it', () => {
    const oracleFindings: ScanFindings = {
      ...findings,
      ports: [
        { port: 1521, name: 'Oracle (ORCL)', protocol: 'Oracle', instance: 'ORCL' },
        { port: 1521, name: 'Oracle (orclpdb1)', protocol: 'Oracle', instance: 'orclpdb1' },
      ],
      users: [],
    }
    const host = { ...web01, services: [...web01.services, { protocol: 'Oracle' as const, port: null, label: null, instance: 'orcl' }] }

    const proposals = scanProposals(host, oracleFindings, 22).filter((p) => p.group === 'Services')

    expect(proposals.map((p) => [p.label, p.checked, Boolean(p.needsName)])).toEqual([['Oracle · orclpdb1', true, false]])
    const draft = toHostDraft(host)
    proposals.forEach((p) => p.apply(draft))
    expect(draft.services.at(-1)).toMatchObject({ protocol: 'Oracle', port: '', instance: 'orclpdb1' })
  })

  it('asks for the service name of a listener an external scan saw, and uses what is typed', () => {
    const external: ScanFindings = { ...findings, ports: [{ port: 1521, name: 'Oracle', protocol: 'Oracle' }], users: [] }

    const [proposal] = scanProposals(web01, external, null).filter((p) => p.group === 'Services')

    expect(proposal).toMatchObject({ label: 'Oracle', checked: false, needsName: { label: 'Service name' } })
    const draft = toHostDraft(web01)
    proposal.apply(draft, ' XEPDB1 ')
    expect(draft.services.at(-1)).toMatchObject({ protocol: 'Oracle', instance: 'XEPDB1' })
  })
})

describe('Tasks ▸ Scan', () => {
  it('asks how to scan over SSH first: no capture, and installing ipmitool, are choices', async () => {
    const scans: unknown[] = []
    const { user } = renderWorkspace({
      'POST /api/hosts/h-web01/scan/internal': (_url, init) => {
        scans.push(JSON.parse(String(init.body)))
        return jsonResponse(200, { status: 'ready', findings, hostKey: null })
      },
    })

    await openMenu(user, 'Tasks', 'Scan', 'Internal', 'ops')
    const dialog = await screen.findByRole('dialog', { name: 'Internal scan of web01' })
    expect(within(dialog).getByRole('checkbox', { name: /Install ipmitool/ })).not.toBeChecked()
    expect(scans).toEqual([])
    await user.selectOptions(within(dialog).getByRole('combobox', { name: /Watch new outgoing connections/ }), '0')
    await user.click(within(dialog).getByRole('checkbox', { name: /Install ipmitool/ }))
    await user.click(within(dialog).getByRole('button', { name: 'Start scan' }))

    await waitFor(() => expect(scans).toEqual([{ serviceIndex: 0, credentialId: 'c-ops', connectionCaptureSeconds: 0, installIpmitool: true }]))
  })

  it('runs an internal scan with a saved credential, confirms the host key, and applies the chosen findings', async () => {
    const scans: unknown[] = []
    let saved: Record<string, unknown> | undefined
    const { user } = renderWorkspace({
      'POST /api/hosts/h-web01/scan/internal': (_url, init) => {
        scans.push(JSON.parse(String(init.body)))
        return scans.length === 1
          ? jsonResponse(200, { status: 'trustRequired', findings: null, hostKey: { algorithm: 'ssh-ed25519', fingerprint: 'abc123' } })
          : jsonResponse(200, { status: 'ready', findings, hostKey: null })
      },
      'PUT /api/hosts/h-web01': (_url, init) => {
        saved = JSON.parse(String(init.body)) as Record<string, unknown>
        return jsonResponse(200, { ...web01, version: 8 })
      },
    })

    await openMenu(user, 'Tasks', 'Scan', 'Internal', 'ops')
    await user.click(await screen.findByRole('button', { name: 'Start scan' }))
    const dialog = await screen.findByRole('dialog', { name: 'Internal scan of web01' })
    expect(await within(dialog).findByText(/SHA256:abc123/)).toBeInTheDocument()
    await user.click(within(dialog).getByRole('button', { name: 'Trust and scan' }))

    const results = await screen.findByRole('dialog', { name: 'Internal scan of web01' })
    expect(await within(results).findByRole('checkbox', { name: 'MAC address' })).toBeChecked()
    expect(within(results).getByRole('checkbox', { name: 'root' })).not.toBeChecked()
    expect(within(results).getByText('3306 (MySQL / MariaDB)')).toBeInTheDocument()
    expect(scans).toEqual([
      { serviceIndex: 0, credentialId: 'c-ops', connectionCaptureSeconds: 20, installIpmitool: false },
      { serviceIndex: 0, credentialId: 'c-ops', connectionCaptureSeconds: 20, installIpmitool: false, trustFingerprint: 'abc123' },
    ])

    await user.click(within(results).getByRole('checkbox', { name: 'Hostname' }))
    await user.click(within(results).getByRole('button', { name: 'Apply 4 changes' }))

    await waitFor(() => expect(saved).toBeDefined())
    expect(saved).toMatchObject({
      hostname: null,
      macAddress: 'BC:24:11:AA:BB:CC',
      version: 7,
      tags: [
        { name: 'site', value: 'DC-A' },
        { name: 'os', value: 'Ubuntu 24.04.1 LTS' },
      ],
      services: [
        { protocol: 'Ssh', port: null },
        { protocol: 'Https', port: null },
      ],
    })
    // The new login has no password: using it asks for one.
    expect((saved!.credentials as unknown[]).slice(1)).toEqual([{ label: null, username: 'dana', domain: null, notes: null }])
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
  })

  it('refreshes the host after the scan, and an editor left open can’t undo what the scan saved', async () => {
    let current = web01
    const versions: unknown[] = []
    const { user } = renderWorkspace({
      'GET /api/hosts': () => jsonResponse(200, [current]),
      'POST /api/hosts/h-web01/scan/internal': () => jsonResponse(200, { status: 'ready', findings, hostKey: null }),
      'PUT /api/hosts/h-web01': (_url, init) => {
        versions.push((JSON.parse(String(init.body)) as { version: number }).version)
        current = { ...web01, name: 'web01-scanned', version: 8 }
        return versions.length === 1 ? jsonResponse(200, current) : jsonResponse(409, { status: 409, detail: 'This item was changed or deleted since you opened it.' })
      },
    })

    await user.click(await screen.findByRole('button', { name: /^web01/ }))
    await user.click(await screen.findByRole('button', { name: 'Edit' }))
    await screen.findByRole('form', { name: 'Edit web01' })
    await openMenu(user, 'Tasks', 'Scan', 'Internal', 'ops')
    await user.click(await screen.findByRole('button', { name: 'Start scan' }))
    await user.click(await screen.findByRole('button', { name: /^Apply/ }))
    expect(await screen.findByRole('button', { name: /^web01-scanned/ })).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /^Save/ }))
    expect(await screen.findByText(/changed or deleted since you opened it/)).toBeInTheDocument()
    expect(versions).toEqual([7, 7])
  }, 20_000)

  it('adds a neighbour from the ARP table as a new host', async () => {
    let created: Record<string, unknown> | undefined
    const neighbors = [
      { ipAddress: '10.0.0.1', macAddress: 'AA:BB:CC:00:00:01', hostId: 'h-gw', hostName: 'gateway', matchedBy: 'ip' as const, newHost: null, note: null },
      {
        ipAddress: '10.0.0.42',
        macAddress: 'DE:AD:BE:EF:00:42',
        hostId: null,
        hostName: null,
        matchedBy: null,
        newHost: { name: '10.0.0.42', hostname: null, ipAddress: '10.0.0.42', macAddress: 'DE:AD:BE:EF:00:42', description: 'Seen in web01’s neighbour table.' },
        note: null,
      },
    ]
    const { user } = renderWorkspace({
      'POST /api/hosts/h-web01/scan/internal': () =>
        jsonResponse(200, { status: 'ready', findings: { ...findings, users: [], ports: [], macAddress: null, hostname: null, operatingSystem: null, neighbors }, hostKey: null }),
      'POST /api/hosts': (_url, init) => {
        created = JSON.parse(String(init.body)) as Record<string, unknown>
        return jsonResponse(201, { ...web01, id: 'h-new', name: '10.0.0.42', ipAddress: '10.0.0.42' })
      },
    })

    await openMenu(user, 'Tasks', 'Scan', 'Internal', 'ops')
    await user.click(await screen.findByRole('button', { name: 'Start scan' }))
    const results = await screen.findByRole('dialog', { name: 'Internal scan of web01' })
    // The known neighbour is summarised, not offered; the unknown one is addable, unchecked.
    expect(within(results).getByText(/gateway \(10\.0\.0\.1\)/)).toBeInTheDocument()
    const add = within(results).getByRole('checkbox', { name: 'Add 10.0.0.42' })
    expect(add).not.toBeChecked()

    await user.click(add)
    await user.click(within(results).getByRole('button', { name: 'Apply 1 change' }))

    await waitFor(() => expect(created).toBeDefined())
    expect(created).toMatchObject({ name: '10.0.0.42', ipAddress: '10.0.0.42', macAddress: 'DE:AD:BE:EF:00:42', isVirtualMachine: false, hypervisorId: null })
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
  })

  it('says how many connections were left out for being outside the recorded networks', async () => {
    const { user } = renderWorkspace({
      'POST /api/hosts/h-web01/scan/internal': () =>
        jsonResponse(200, {
          status: 'ready',
          findings: {
            ...findings,
            connections: [
              { virtualMachineId: null, targetAddress: '10.0.0.40', port: 5432, transport: 'tcp', method: 'socket', service: 'PostgreSQL', hostId: 'h-web01', hostName: 'web01' },
            ],
            connectionsOutsideNetworks: 3,
          },
          hostKey: null,
        }),
    })

    await openMenu(user, 'Tasks', 'Scan', 'Internal', 'ops')
    await user.click(await screen.findByRole('button', { name: 'Start scan' }))
    const summary = await screen.findByRole('region', { name: 'Outgoing connections' })
    expect(summary).toHaveTextContent('1 connection from this host')
    expect(summary).toHaveTextContent('3 connections to addresses outside the networks set in Settings ▸ Limits weren’t recorded.')
  })

  it('asks for a login when the internal scan uses one-off credentials', async () => {
    let scanBody: unknown
    const { user } = renderWorkspace({
      'POST /api/hosts/h-web01/scan/internal': (_url, init) => {
        scanBody = JSON.parse(String(init.body))
        return jsonResponse(200, { status: 'ready', findings: { ...findings, users: [], ports: [], macAddress: null, hostname: null, operatingSystem: null }, hostKey: null })
      },
    })

    await openMenu(user, 'Tasks', 'Scan', 'Internal', 'Enter credentials')
    const prompt = await screen.findByRole('dialog', { name: 'Enter credentials' })
    await user.type(within(prompt).getByLabelText('Username'), 'admin')
    await user.type(within(prompt).getByLabelText('Password'), 's3cret')
    await user.click(within(prompt).getByRole('button', { name: 'Scan' }))
    await user.click(await screen.findByRole('button', { name: 'Start scan' }))

    expect(await screen.findByText('The scan found nothing that the host doesn’t already have.')).toBeInTheDocument()
    expect(scanBody).toEqual({ serviceIndex: 0, username: 'admin', password: 's3cret', connectionCaptureSeconds: 20, installIpmitool: false })
  })

  it('starts an external scan only after the warning, and reports failures', async () => {
    let scans = 0
    const { user } = renderWorkspace({
      'POST /api/hosts/h-web01/scan/external': () => {
        scans++
        return jsonResponse(502, { title: 'Bad Gateway', status: 502, detail: '“web01” couldn’t be resolved to an address.', code: 'host_not_found' })
      },
    })

    await openMenu(user, 'Tasks', 'Scan', 'External')
    const dialog = await screen.findByRole('dialog', { name: 'External scan of web01' })
    expect(within(dialog).getByText(/Network monitoring will see this as a port scan/)).toBeInTheDocument()
    expect(scans).toBe(0)

    await user.click(within(dialog).getByRole('button', { name: 'Start scan' }))
    expect(await within(dialog).findByText('“web01” couldn’t be resolved to an address.')).toBeInTheDocument()
    expect(scans).toBe(1)
  })

  it('is only offered on hosts the user can manage', async () => {
    const { user } = renderWorkspace({}, [{ ...web01, canManage: false }])

    fireEvent.contextMenu(await screen.findByRole('button', { name: /web01/ }))
    expect(screen.getByRole('menuitem', { name: /^Connect/ })).toBeInTheDocument()
    expect(screen.queryByRole('menuitem', { name: /^Tasks/ })).not.toBeInTheDocument()
    await user.keyboard('{Escape}')
  })
})

describe('credentials without a password', () => {
  it('ask for the password when connecting, with the username filled in', async () => {
    const host: Host = {
      ...web01,
      credentials: [{ id: 'c-dana', label: null, username: 'dana', domain: null, notes: null, hasPassword: false, hasPrivateKey: false }],
    }
    const { user } = renderWorkspace({}, [host])

    fireEvent.contextMenu(await screen.findByRole('button', { name: /web01/ }))
    await user.hover(screen.getByRole('menuitem', { name: /^Connect/ }))
    await user.hover(screen.getByRole('menuitem', { name: /^SSH/ }))
    const dana = screen.getByRole('menuitem', { name: /^dana/ })
    expect(dana).toHaveTextContent('Asks for password')
    expect(dana).not.toHaveAttribute('aria-disabled', 'true')
    await user.click(dana)

    const prompt = await screen.findByRole('dialog', { name: 'Enter credentials' })
    expect(within(prompt).getByLabelText('Username')).toHaveValue('dana')
    expect(within(prompt).getByLabelText('Password')).toHaveFocus()
  })
})
