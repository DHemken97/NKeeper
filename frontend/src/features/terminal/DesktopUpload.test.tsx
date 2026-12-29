import { act, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { antiforgeryRoute, jsonResponse, mockFetch } from '../../test/http'
import { DesktopSession } from './components/DesktopSession'
import type { RemoteSession } from './types'

// The Guacamole client needs a real canvas; a fake is enough to reach a connected desktop.
vi.mock('../../vendor/guacamole-common-js/guacamole.js', () => {
  class Tunnel {
    static State = { OPEN: 1, CLOSED: 2 }
    setState() {}
  }
  class Client {
    getDisplay() {
      return { getElement: () => document.createElement('div'), getWidth: () => 1, getHeight: () => 1, scale() {} }
    }
    connect() {}
    disconnect() {}
    sendKeyEvent() {}
  }
  class Mouse {
    onEach() {}
  }
  class Keyboard {
    reset() {}
  }
  class Parser {
    receive() {}
  }
  return { default: { Tunnel, Client, Mouse, Keyboard, Parser, AudioPlayer: { getSupportedTypes: () => [] } } }
})

class FakeWebSocket {
  static readonly OPEN = 1
  static last: FakeWebSocket
  readyState = 1
  onmessage: ((event: { data: string }) => void) | null = null
  constructor() {
    FakeWebSocket.last = this
  }
  send() {}
  close() {}
}

beforeEach(() => {
  vi.stubGlobal('WebSocket', FakeWebSocket)
  vi.stubGlobal(
    'ResizeObserver',
    class {
      observe() {}
      disconnect() {}
    },
  )
})
afterEach(() => vi.unstubAllGlobals())

function connect(protocol: 'rdp' | 'vnc', uploadId: string | null) {
  const session = {
    id: 's1',
    hostId: 'h1',
    title: 'win01',
    protocol,
    request: { hostId: 'h1', serviceIndex: 0, credentialId: 'c1' },
  } as unknown as RemoteSession
  const view = render(<DesktopSession session={session} active onShowHost={() => {}} onEnded={() => {}} />)
  act(() => FakeWebSocket.last.onmessage?.({ data: JSON.stringify({ type: 'connected', target: 'win01', uploadId }) }))
  return view
}

describe('uploading to a remote desktop', () => {
  it('sends each file to the session and says where they are', async () => {
    const names: string[] = []
    vi.stubGlobal(
      'fetch',
      mockFetch({
        ...antiforgeryRoute,
        'POST /api/rdp/files/up1': (_url, init) => {
          const { name } = (init.body as FormData).get('file') as File
          names.push(name)
          return jsonResponse(200, { name, folder: '\\\\tsclient\\NKeeper' })
        },
      }),
    )
    connect('rdp', 'up1')

    expect(screen.getByRole('button', { name: 'Upload file' })).toBeEnabled()
    await userEvent.upload(screen.getByLabelText('Files to upload'), [new File(['a'], 'a.txt'), new File(['b'], 'b.txt')])

    expect(await screen.findByText('2 files uploaded to \\\\tsclient\\NKeeper')).toBeInTheDocument()
    expect(names).toEqual(['a.txt', 'b.txt'])
  })

  it('shows why an upload failed, and lets it be tried again', async () => {
    vi.stubGlobal(
      'fetch',
      mockFetch({
        ...antiforgeryRoute,
        'POST /api/rdp/files/up1': () => jsonResponse(400, { status: 400, detail: 'Its disk may be full.' }),
      }),
    )
    connect('rdp', 'up1')
    await userEvent.upload(screen.getByLabelText('Files to upload'), new File(['a'], 'a.txt'))

    expect(await screen.findByText('Its disk may be full.')).toBeInTheDocument()
    await waitFor(() => expect(screen.getByRole('button', { name: 'Upload file' })).toBeEnabled())
  })

  it('is off when the server has no folder for uploads', () => {
    connect('rdp', null)
    expect(screen.getByRole('button', { name: 'Upload file' })).toBeDisabled()
  })

  it('is not offered for VNC', () => {
    connect('vnc', null)
    expect(screen.getByRole('button', { name: 'Fullscreen' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Upload file' })).not.toBeInTheDocument()
  })
})
