import { act, render, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider } from 'react-router'
import { beforeEach, describe, expect, it } from 'vitest'
import { routes } from '../../app/router'
import { jsonResponse, mockFetch } from '../../test/http'
import { mockMedia } from '../../test/media'
import { AuthProvider } from '../auth/components/AuthProvider'
import { withCtrl } from '../terminal/terminalKeys'
import type { Host } from './types'

const user = { id: 'u1', userName: 'admin', email: 'admin@example.com', roles: ['Administrator'] }
const web01: Host = {
  id: 'h-web01',
  name: 'web01',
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
  credentials: [],
  trustedKeys: [],
  canManage: true,
  createdAtUtc: '2026-10-01T12:00:00Z',
  updatedAtUtc: '2026-10-01T12:00:00Z',
  version: 1,
}

function renderAt(path: string) {
  mockFetch({ 'GET /api/auth/me': () => jsonResponse(200, user), 'GET /api/hosts': () => jsonResponse(200, [web01]) })
  const router = createMemoryRouter(routes, { initialEntries: [path] })
  render(
    <AuthProvider>
      <RouterProvider router={router} />
    </AuthProvider>,
  )
  return { router, user: userEvent.setup() }
}

describe('on a phone', () => {
  beforeEach(() => mockMedia(() => true))

  it('a button beside each host opens its menu, without opening the host', async () => {
    const { router, user } = renderAt('/')

    await user.click(await screen.findByRole('button', { name: 'Menu for web01' }))

    const menu = screen.getByRole('menu', { name: 'Actions for web01' })
    expect(within(menu).getByRole('menuitem', { name: 'Tasks' })).toBeInTheDocument()
    expect(router.state.location.search).toBe('')
  })

  it('reports are chosen from a drop-down, leaving the screen to the report', async () => {
    const { router, user } = renderAt('/reports/ip-addresses')

    const select = await screen.findByRole('combobox', { name: 'Report' })
    expect(select).toHaveDisplayValue('IP address map')
    await act(() => user.selectOptions(select, 'vm-resources'))

    expect(router.state.location.pathname).toBe('/reports/vm-resources')
  })
})

describe('Ctrl on the terminal’s keys', () => {
  it('turns the next character into its control code, and leaves the rest', () => {
    expect(withCtrl('c')).toBe('\x03')
    expect(withCtrl('Z')).toBe('\x1a')
    expect(withCtrl('[')).toBe('\x1b')
    expect(withCtrl('\x1b[A')).toBe('\x1b[A')
    expect(withCtrl('5')).toBe('5')
  })
})
