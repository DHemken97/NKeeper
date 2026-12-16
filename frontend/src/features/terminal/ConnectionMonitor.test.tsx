import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { routes } from '../../app/router'
import { antiforgeryRoute, jsonResponse, mockFetch } from '../../test/http'
import { AuthProvider } from '../auth/components/AuthProvider'
import type { Host } from '../inventory/types'
import {
  connectionMatches,
  connectionsCsv,
  formatAge,
  historyCsv,
  mergeHistory,
  type ConnectionSnapshot,
  type MonitoredConnection,
} from './connections'

const admin = { id: 'u1', userName: 'admin', email: 'admin@example.com', roles: ['Administrator'], mustChangePassword: false }

function host(id: string, name: string, ipAddress: string): Host {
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
    services: [{ protocol: 'Ssh', port: null, label: null }],
    credentials: [{ id: 'c-root', label: null, username: 'root', domain: null, notes: null, hasPassword: true, hasPrivateKey: false }],
    trustedKeys: [],
    createdAtUtc: '2026-10-01T00:00:00Z',
    updatedAtUtc: '2026-10-01T00:00:00Z',
    version: 1,
    canManage: true,
  }
}

const app01 = host('h-app01', 'app01', '10.0.0.30')
const db01 = host('h-db01', 'db01', '10.0.2.9')

function connection(id: string, overrides: Partial<MonitoredConnection> = {}): MonitoredConnection {
  return {
    id,
    protocol: 'tcp',
    state: 'ESTAB',
    direction: 'out',
    localAddress: '10.0.0.30',
    localPort: 40112,
    remoteAddress: '10.0.2.9',
    remotePort: 5432,
    service: 'PostgreSQL',
    receiveQueue: 0,
    sendQueue: 0,
    processes: [{ name: 'java', pid: 2222 }],
    user: 'dana',
    firstSeenUtc: '2026-12-16T09:00:00Z',
    openAtStart: true,
    ...overrides,
  }
}

const java = connection('tcp 10.0.0.30:40112 10.0.2.9:5432')
const ssh = connection('tcp 10.0.0.30:22 10.0.0.9:51234', {
  direction: 'in',
  localPort: 22,
  remoteAddress: '10.0.0.9',
  remotePort: 51234,
  service: 'SSH',
  processes: [{ name: 'sshd', pid: 1234 }],
  user: 'root',
  sendQueue: 36,
})
const loopback = connection('tcp 127.0.0.1:41000 127.0.0.1:5432', { localAddress: '127.0.0.1', localPort: 41000, remoteAddress: '127.0.0.1' })

function snapshot(connections: MonitoredConnection[], atUtc = '2026-12-16T09:00:00Z', extra: Partial<ConnectionSnapshot> = {}): ConnectionSnapshot {
  return { atUtc, connections, listening: 4, root: true, canClose: true, problem: null, ...extra }
}

describe('connection history', () => {
  it('keeps one row per server, however many connections and ports, with when it was last seen', () => {
    let { history, seenIds } = mergeHistory(new Map(), new Map(), snapshot([java, ssh]))
    const second = connection('tcp 10.0.0.30:40300 10.0.2.9:5432', { localPort: 40300, processes: [{ name: 'psql', pid: 3000 }], openAtStart: false })
    ;({ history, seenIds } = mergeHistory(history, seenIds, snapshot([java, second], '2026-12-16T09:00:05Z')))
    ;({ history, seenIds } = mergeHistory(history, seenIds, snapshot([], '2026-12-16T09:00:10Z')))

    const postgres = history.get('out|tcp|10.0.2.9|5432')!
    expect(postgres).toMatchObject({ connections: 2, openNow: 0, programs: ['java', 'psql'], firstSeenUtc: '2026-12-16T09:00:00Z', lastSeenUtc: '2026-12-16T09:00:05Z' })
    // Coming in, the server port is the host's own: every SSH client from 10.0.0.9 is one row.
    expect(history.get('in|tcp|10.0.0.9|22')).toMatchObject({ connections: 1, lastSeenUtc: '2026-12-16T09:00:00Z' })
    expect(historyCsv([postgres], (a) => (a === '10.0.2.9' ? 'db01' : undefined)).split('\r\n')[1]).toBe(
      'Out,TCP,10.0.2.9,db01,5432,PostgreSQL,"java, psql",dana,before 2026-12-16T09:00:00Z,2026-12-16T09:00:05Z,2,0',
    )
  })

  it('finds connections by program, address, user or the remote host’s name, and filters loopback and direction', () => {
    const filters = { find: '', direction: 'all' as const, hideLoopback: true }
    expect(connectionMatches(loopback, filters)).toBe(false)
    expect(connectionMatches(loopback, { ...filters, hideLoopback: false })).toBe(true)
    expect(connectionMatches(ssh, { ...filters, direction: 'out' })).toBe(false)
    expect(connectionMatches(java, { ...filters, find: 'JAVA' })).toBe(true)
    expect(connectionMatches(java, { ...filters, find: 'db01' }, 'db01')).toBe(true)
    expect(connectionMatches(java, { ...filters, find: 'dana' })).toBe(true)
    expect(connectionMatches(java, { ...filters, find: 'nginx' })).toBe(false)
    expect(formatAge(45_000)).toBe('45 s')
    expect(formatAge(3_900_000)).toBe('1 h 5 min')
    expect(connectionsCsv([java], () => 'db01').split('\r\n')[1]).toBe(
      'java (2222),dana,Out,TCP,10.0.0.30:40112,10.0.2.9:5432,db01,PostgreSQL,ESTAB,0,0,before 2026-12-16T09:00:00Z',
    )
  })
})

class FakeWebSocket {
  static readonly OPEN = 1
  static instances: FakeWebSocket[] = []
  readyState = 0
  sent: string[] = []
  closed = false
  onopen: (() => void) | null = null
  onmessage: ((event: { data: string }) => void) | null = null
  onclose: (() => void) | null = null
  url: string

  constructor(url: string) {
    this.url = url
    FakeWebSocket.instances.push(this)
  }

  send(data: string) {
    this.sent.push(data)
  }

  close() {
    this.closed = true
    this.readyState = 3
  }

  accept() {
    this.readyState = 1
    act(() => this.onopen?.())
  }

  receive(message: unknown) {
    act(() => this.onmessage?.({ data: JSON.stringify(message) }))
  }

  json() {
    return this.sent.map((m) => JSON.parse(m) as Record<string, unknown>)
  }
}

beforeEach(() => {
  FakeWebSocket.instances = []
  vi.stubGlobal('WebSocket', FakeWebSocket)
})

afterEach(() => {
  vi.unstubAllGlobals()
})

async function openMonitor() {
  mockFetch({
    ...antiforgeryRoute,
    'GET /api/auth/me': () => jsonResponse(200, admin),
    'GET /api/hosts': () => jsonResponse(200, [app01, db01]),
  })
  render(
    <AuthProvider>
      <RouterProvider router={createMemoryRouter(routes, { initialEntries: ['/'] })} />
    </AuthProvider>,
  )
  const user = userEvent.setup()
  fireEvent.contextMenu(await screen.findByRole('button', { name: /app01/ }))
  await user.hover(screen.getByRole('menuitem', { name: 'Connect' }))
  await user.hover(screen.getByRole('menuitem', { name: 'Tools' }))
  await user.hover(screen.getByRole('menuitem', { name: /Connection Monitor/ }))
  await user.click(screen.getByRole('menuitem', { name: /^root/ }))
  await waitFor(() => expect(FakeWebSocket.instances).toHaveLength(1))
  const socket = FakeWebSocket.instances[0]
  socket.accept()
  return { user, socket, panel: within(await screen.findByRole('tabpanel', { name: 'app01 connections' })) }
}

describe('connection monitor', () => {
  it('confirms the host key, then lists connections with their programs and NKeeper hosts', async () => {
    const { user, socket, panel } = await openMonitor()

    expect(socket.url).toContain('/api/connections/monitor')
    expect(socket.json()[0]).toEqual({ type: 'start', hostId: 'h-app01', serviceIndex: 0, credentialId: 'c-root', intervalSeconds: 5 })

    socket.receive({ type: 'hostKey', status: 'unknown', kind: 'ssh', port: 22, algorithm: 'ssh-ed25519', fingerprint: 'abc123' })
    await user.click(await panel.findByRole('button', { name: /Trust/ }))
    expect(socket.json().at(-1)).toEqual({ type: 'hostKeyDecision', trust: true })

    socket.receive({ type: 'connected', target: 'root@10.0.0.30:22' })
    socket.receive({ type: 'snapshot', ...snapshot([java, ssh, loopback]) })

    const table = within(panel.getByRole('table', { name: 'Open connections' }))
    expect(table.getByText('java (2222)')).toBeInTheDocument()
    expect(table.getByRole('button', { name: 'db01' })).toBeInTheDocument()
    expect(table.getByText('sshd (1234)')).toBeInTheDocument()
    // Loopback is hidden until asked for.
    expect(table.getAllByRole('row')).toHaveLength(3)
    await user.click(panel.getByRole('checkbox', { name: 'Hide loopback' }))
    expect(within(panel.getByRole('table', { name: 'Open connections' })).getAllByRole('row')).toHaveLength(4)

    await user.selectOptions(panel.getByRole('combobox', { name: 'Direction' }), 'in')
    expect(panel.queryByText('java (2222)')).not.toBeInTheDocument()
    expect(panel.getByText('sshd (1234)')).toBeInTheDocument()
  })

  it('closes a connection after asking, and pauses reading while the tab is hidden', async () => {
    const { user, socket, panel } = await openMonitor()
    socket.receive({ type: 'connected', target: 'root@10.0.0.30:22' })
    socket.receive({ type: 'snapshot', ...snapshot([java]) })

    fireEvent.contextMenu(panel.getByText('java (2222)'))
    await user.click(screen.getByRole('menuitem', { name: /Close connection/ }))
    const dialog = within(screen.getByRole('dialog', { name: 'Close this connection?' }))
    expect(dialog.getByText('10.0.2.9:5432 · db01')).toBeInTheDocument()
    await user.click(dialog.getByRole('button', { name: 'Close connection' }))
    expect(socket.json().at(-1)).toEqual({ type: 'close', id: java.id })

    socket.receive({ type: 'closeResult', id: java.id, ok: true, message: 'Closed 10.0.0.30:40112 ↔ 10.0.2.9:5432.' })
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(panel.getByText('Closed 10.0.0.30:40112 ↔ 10.0.2.9:5432.')).toBeInTheDocument()

    // Showing the host's details hides the tab: the server is told to stop reading until it's back.
    await user.click(screen.getByRole('tab', { name: /Details/ }))
    await waitFor(() => expect(socket.json().at(-1)).toEqual({ type: 'interval', seconds: 0 }))
  })

  it('can’t close without Manage and root, and says why programs are missing', async () => {
    const { user, socket, panel } = await openMonitor()
    socket.receive({ type: 'connected', target: 'ops@10.0.0.30:22' })
    socket.receive({ type: 'snapshot', ...snapshot([connection(java.id, { processes: [] })], undefined, { root: false, canClose: false }) })

    expect(panel.getByText(/This login isn’t root and can’t use sudo/)).toBeInTheDocument()
    fireEvent.contextMenu(panel.getByText('10.0.0.30:40112'))
    expect(screen.getByRole('menuitem', { name: /Close connection/ })).toHaveAttribute('aria-disabled', 'true')
    await user.keyboard('{Escape}')
  })

  it('preserves every server seen while the tab is open, and stopping closes the session', async () => {
    const { user, socket, panel } = await openMonitor()
    socket.receive({ type: 'connected', target: 'root@10.0.0.30:22' })
    socket.receive({ type: 'snapshot', ...snapshot([java, ssh]) })

    await user.click(panel.getByRole('checkbox', { name: 'Preserve History' }))
    socket.receive({ type: 'snapshot', ...snapshot([ssh], '2026-12-16T09:00:05Z') })

    await user.click(panel.getByRole('button', { name: 'History (2)' }))
    const history = within(panel.getByRole('table', { name: 'Connection history' }))
    expect(history.getAllByRole('row')).toHaveLength(3)
    const postgresRow = history.getByRole('button', { name: 'db01' }).closest('tr')!
    // Closed since: no longer "Now", and none open.
    expect(within(postgresRow).queryByText('Now')).not.toBeInTheDocument()
    expect(within(postgresRow).getAllByRole('cell').at(-1)).toHaveTextContent('0')

    await user.click(screen.getByRole('button', { name: 'Stop' }))
    expect(socket.closed).toBe(true)
    expect(panel.getByText(/Stopped at/)).toBeInTheDocument()
    // What was seen stays on screen.
    expect(panel.getByRole('table', { name: 'Connection history' })).toBeInTheDocument()
  })
})
