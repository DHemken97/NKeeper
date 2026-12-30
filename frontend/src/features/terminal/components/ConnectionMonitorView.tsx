import { useEffect, useMemo, useRef, useState, type KeyboardEvent, type MouseEvent } from 'react'
import { Alert } from '../../../components/ui/Alert'
import { Button } from '../../../components/ui/Button'
import { Checkbox } from '../../../components/ui/Checkbox'
import { ContextMenu, type MenuEntry } from '../../../components/ui/ContextMenu'
import { Dialog } from '../../../components/ui/Dialog'
import { apiWebSocketUrl } from '../../../lib/api'
import { useInventoryLimits } from '../../inventory/limits'
import { createLocator } from '../../inventory/locations'
import type { Host } from '../../inventory/types'
import { downloadCsv } from '../../reports/download'
import {
  connectionMatches,
  connectionsCsv,
  endpoint,
  formatAge,
  historyCsv,
  historyMatches,
  mergeHistory,
  programsText,
  servicePort,
  type ConnectionFilters,
  type ConnectionSnapshot,
  type HistoryEntry,
  type MonitoredConnection,
} from '../connections'
import type { HostKeyMessage, RemoteSession, SessionPhase } from '../types'
import styles from './ConnectionMonitor.module.css'
import { EndedCard, OpeningCard, SessionStatusBar, TrustCard } from './SessionChrome'
import sessionStyles from './Session.module.css'

interface ConnectionMonitorViewProps {
  session: RemoteSession
  active: boolean
  /** NKeeper's hosts, to name remote addresses. */
  hosts: Host[] | undefined
  onShowHost: (hostId: string) => void
}

const REFRESH_CHOICES = [
  { seconds: 0, label: 'Off' },
  { seconds: 2, label: '2 s' },
  { seconds: 5, label: '5 s' },
  { seconds: 10, label: '10 s' },
  { seconds: 30, label: '30 s' },
]

const timeFormat = new Intl.DateTimeFormat(undefined, { timeStyle: 'medium' })

type ServerMessage =
  | { type: 'status'; target?: string }
  | { type: 'connected'; target: string }
  | (HostKeyMessage & { type: 'hostKey' })
  | ({ type: 'snapshot' } & ConnectionSnapshot)
  | { type: 'closeResult'; id: string; ok: boolean; message: string }
  | { type: 'error'; code: string; message: string }
  | { type: 'closed'; message: string }

/** Whether a connection can be closed: an open TCP one. */
const closable = (c: MonitoredConnection) => c.protocol === 'tcp' && c.state !== 'TIME-WAIT' && c.state !== 'CLOSED'

/** Connections in a fixed order: by program, then remote address and port, so rows don't jump about between readings. */
function byProgram(a: MonitoredConnection, b: MonitoredConnection): number {
  const name = (c: MonitoredConnection) => c.processes[0]?.name ?? '￿'
  return name(a).localeCompare(name(b)) || a.remoteAddress.localeCompare(b.remoteAddress, undefined, { numeric: true }) || a.remotePort - b.remotePort || a.localPort - b.localPort
}

/**
 * Connect ▸ Tools ▸ Connection Monitor: the host's open connections, read with ss over SSH every few
 * seconds while the tab is open, with the program, owner, direction and remote host of each. Right-click
 * a connection (or Shift+F10) to close it. Preserve History keeps every server the host talked to while
 * the tab is open. Closing the tab stops reading; nothing is left running on the host.
 */
export function ConnectionMonitorView({ session, active, hosts, onShowHost }: ConnectionMonitorViewProps) {
  const [phase, setPhase] = useState<SessionPhase>({ kind: 'connecting' })
  const [running, setRunning] = useState(true)
  const [attempt, setAttempt] = useState(0)
  const [snapshot, setSnapshot] = useState<ConnectionSnapshot | null>(null)
  const [interval, setIntervalSeconds] = useState(5)
  const [filters, setFilters] = useState<ConnectionFilters>({ find: '', direction: 'all', hideLoopback: true })
  const [preserve, setPreserve] = useState(false)
  const [history, setHistory] = useState<{ entries: Map<string, HistoryEntry>; ids: Map<string, Set<string>> }>({ entries: new Map(), ids: new Map() })
  const [view, setView] = useState<'open' | 'history'>('open')
  const [menu, setMenu] = useState<{ x: number; y: number; connection: MonitoredConnection } | null>(null)
  const [closing, setClosing] = useState<MonitoredConnection | null>(null)
  const [closeBusy, setCloseBusy] = useState(false)
  const [closeError, setCloseError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const socketRef = useRef<WebSocket | null>(null)
  const preserveRef = useRef(preserve)
  // What the server should be told when the socket opens: the chosen refresh, or 0 while the tab is hidden.
  const wantedInterval = active ? interval : 0
  const wantedRef = useRef(wantedInterval)

  useEffect(() => {
    preserveRef.current = preserve
  }, [preserve])

  useEffect(() => {
    wantedRef.current = wantedInterval
  }, [wantedInterval])

  const { locationTags } = useInventoryLimits()
  const locator = useMemo(() => createLocator(hosts ?? [], locationTags), [hosts, locationTags])
  const monitored = hosts?.find((h) => h.id === session.request.hostId) ?? null
  const hostAt = (address: string) => locator.resolve(monitored, address).host ?? undefined
  const hostName = (address: string) => hostAt(address)?.name

  useEffect(() => {
    if (!running) {
      return
    }
    const request = session.request
    const socket = new WebSocket(apiWebSocketUrl('/api/connections/monitor'))
    socketRef.current = socket
    socket.onopen = () => {
      socket.send(
        JSON.stringify({
          type: 'start',
          hostId: request.hostId,
          serviceIndex: request.serviceIndex,
          credentialId: request.credentialId,
          username: request.oneOff?.username,
          password: request.oneOff?.password,
          intervalSeconds: wantedRef.current,
        }),
      )
    }
    socket.onmessage = (event: MessageEvent<string>) => {
      const message = JSON.parse(event.data) as ServerMessage
      switch (message.type) {
        case 'status':
          setPhase({ kind: 'connecting', target: message.target })
          break
        case 'hostKey':
          setPhase((current) => ({ kind: 'hostKey', prompt: message, target: current.target }))
          break
        case 'connected':
          setPhase({ kind: 'connected', target: message.target })
          break
        case 'snapshot': {
          const reading: ConnectionSnapshot = message
          setSnapshot(reading)
          if (preserveRef.current) {
            setHistory((current) => {
              const merged = mergeHistory(current.entries, current.ids, reading)
              return { entries: merged.history, ids: merged.seenIds }
            })
          }
          break
        }
        case 'closeResult':
          setCloseBusy(false)
          if (message.ok) {
            setClosing(null)
            setNotice(message.message)
          } else {
            setCloseError(message.message)
          }
          break
        case 'error':
          setRunning(false)
          setPhase((current) => ({ kind: 'ended', message: message.message, code: message.code, target: current.target }))
          break
        case 'closed':
          setRunning(false)
          setPhase((current) => ({ kind: 'ended', message: message.message, target: current.target }))
          break
      }
    }
    socket.onclose = () => {
      setRunning(false)
      setPhase((current) => (current.kind === 'ended' ? current : { kind: 'ended', message: 'The connection monitor stopped: the connection to NKeeper was lost.', target: current.target }))
    }
    return () => {
      socket.onclose = null
      socket.onmessage = null
      // Closing the socket ends the SSH connection: nothing keeps running on the host.
      socket.close()
      socketRef.current = null
    }
  }, [session.request, running, attempt])

  // The server reads again on its own; a hidden tab pauses it (and showing it again reads at once).
  useEffect(() => {
    if (phase.kind === 'connected') {
      socketRef.current?.send(JSON.stringify({ type: 'interval', seconds: wantedInterval }))
    }
  }, [phase.kind, wantedInterval])

  function send(message: object) {
    if (socketRef.current?.readyState === WebSocket.OPEN) {
      socketRef.current.send(JSON.stringify(message))
    }
  }

  function decide(trust: boolean) {
    send({ type: 'hostKeyDecision', trust })
    // Rejected, the server answers with why and ends.
    setPhase((current) => ({ kind: 'connecting', target: current.target }))
  }

  function start() {
    setNotice(null)
    setPhase((current) => ({ kind: 'connecting', target: current.target }))
    setRunning(true)
    setAttempt((n) => n + 1)
  }

  function stop() {
    setRunning(false)
    setPhase((current) => ({ kind: 'ended', message: 'Stopped: the host isn’t being read.', code: 'stopped', target: current.target }))
  }

  function togglePreserve(on: boolean) {
    setPreserve(on)
    if (on && snapshot) {
      // Starts from what's open now.
      const merged = mergeHistory(new Map(), new Map(), snapshot)
      setHistory({ entries: merged.history, ids: merged.seenIds })
    } else if (!on) {
      setHistory({ entries: new Map(), ids: new Map() })
      setView('open')
    }
  }

  function askToClose(connection: MonitoredConnection) {
    setCloseError(null)
    setClosing(connection)
  }

  function close(connection: MonitoredConnection) {
    setCloseBusy(true)
    setCloseError(null)
    send({ type: 'close', id: connection.id })
  }

  function menuEntries(c: MonitoredConnection): MenuEntry[] {
    const host = hostAt(c.remoteAddress)
    const program = c.processes[0]?.name
    const canClose = snapshot?.canClose === true && closable(c) && running
    return [
      { kind: 'header', label: `${endpoint(c.remoteAddress, c.remotePort)}${host ? ` · ${host.name}` : ''}` },
      {
        kind: 'item',
        label: 'Close connection…',
        detail: !closable(c) ? 'Only open TCP' : !snapshot?.canClose ? 'Needs Manage and root' : undefined,
        disabled: !canClose,
        onSelect: () => askToClose(c),
      },
      { kind: 'separator' },
      ...(host ? [{ kind: 'item', label: `Show ${host.name}`, onSelect: () => onShowHost(host.id) } as const] : []),
      ...(program ? [{ kind: 'item', label: `Only ${program}`, onSelect: () => setFilters((f) => ({ ...f, find: program })) } as const] : []),
      { kind: 'item', label: `Only ${c.remoteAddress}`, onSelect: () => setFilters((f) => ({ ...f, find: c.remoteAddress })) },
      { kind: 'separator' },
      { kind: 'item', label: 'Copy remote address', onSelect: () => void navigator.clipboard?.writeText(c.remoteAddress).catch(() => {}) },
      {
        kind: 'item',
        label: 'Copy row',
        onSelect: () => void navigator.clipboard?.writeText(connectionsCsv([c], hostName).split('\r\n')[1]).catch(() => {}),
      },
    ]
  }

  function openMenu(event: MouseEvent, connection: MonitoredConnection) {
    event.preventDefault()
    setMenu({ x: event.clientX, y: event.clientY, connection })
  }

  function onRowKeyDown(event: KeyboardEvent<HTMLTableRowElement>, connection: MonitoredConnection) {
    if (event.key === 'ContextMenu' || (event.shiftKey && event.key === 'F10')) {
      event.preventDefault()
      const rect = event.currentTarget.getBoundingClientRect()
      setMenu({ x: rect.left + 40, y: rect.bottom, connection })
    } else if (event.key === 'Delete' && snapshot?.canClose && closable(connection) && running) {
      event.preventDefault()
      askToClose(connection)
    }
  }

  const connections = (snapshot?.connections ?? []).filter((c) => connectionMatches(c, filters, hostName(c.remoteAddress))).sort(byProgram)
  const historyRows = [...history.entries.values()]
    .filter((e) => historyMatches(e, filters, hostName(e.remoteAddress)))
    .sort((a, b) => b.lastSeenUtc.localeCompare(a.lastSeenUtc) || a.remoteAddress.localeCompare(b.remoteAddress, undefined, { numeric: true }))
  const all = snapshot?.connections ?? []
  const counts = { in: all.filter((c) => c.direction === 'in').length, out: all.filter((c) => c.direction === 'out').length }
  const readAt = snapshot ? Date.parse(snapshot.atUtc) : 0
  const stopped = phase.kind === 'ended' && phase.code === 'stopped'
  const remote = (address: string, port: number) => {
    const host = hostAt(address)
    return (
      <>
        <span className={styles.mono}>{endpoint(address, port)}</span>
        {host ? (
          <>
            {' '}
            <button type="button" className={styles.hostLink} onClick={() => onShowHost(host.id)}>
              {host.name}
            </button>
          </>
        ) : null}
      </>
    )
  }

  return (
    <div className={sessionStyles.session} hidden={!active} role="tabpanel" aria-label={`${session.title} connections`}>
      <SessionStatusBar phase={phase}>
        {running ? (
          <>
            <Button variant="ghost" size="sm" onClick={() => send({ type: 'refresh' })} disabled={phase.kind !== 'connected'}>
              Refresh
            </Button>
            <Button variant="ghost" size="sm" onClick={stop}>
              Stop
            </Button>
          </>
        ) : (
          <Button variant="ghost" size="sm" onClick={start}>
            {snapshot ? 'Start again' : 'Connect'}
          </Button>
        )}
      </SessionStatusBar>

      <div className={`${sessionStyles.terminalArea} ${sessionStyles.webArea}`}>
        {(phase.kind === 'connecting' || phase.kind === 'connected') && !snapshot ? <OpeningCard /> : null}
        {phase.kind === 'hostKey' ? <TrustCard prompt={phase.prompt} target={phase.target} onDecide={decide} /> : null}
        {phase.kind === 'ended' && !snapshot && !stopped ? (
          <EndedCard message={phase.message} code={phase.code} canReconnect onReconnect={start} onShowHost={() => onShowHost(session.hostId)} />
        ) : null}

        {snapshot && phase.kind !== 'hostKey' ? (
          <div className={styles.page}>
            <header className={styles.header}>
              <div>
                <h2>Open Connections</h2>
                <p>
                  {all.length} {all.length === 1 ? 'connection' : 'connections'} · {counts.out} out · {counts.in} in · {snapshot.listening} listening · read{' '}
                  {timeFormat.format(new Date(snapshot.atUtc))}
                </p>
              </div>
              <div className={styles.toolbar}>
                <label className={styles.field}>
                  Auto-refresh
                  <select value={interval} onChange={(e) => setIntervalSeconds(Number(e.target.value))} disabled={!running}>
                    {REFRESH_CHOICES.map((choice) => (
                      <option key={choice.seconds} value={choice.seconds}>
                        {choice.label}
                      </option>
                    ))}
                  </select>
                </label>
                <Checkbox label="Preserve History" checked={preserve} onChange={(e) => togglePreserve(e.target.checked)} />
                <Button
                  size="sm"
                  variant="secondary"
                  onClick={() =>
                    view === 'history'
                      ? downloadCsv(`${session.title}-connection-history.csv`, historyCsv(historyRows, hostName))
                      : downloadCsv(`${session.title}-connections.csv`, connectionsCsv(connections, hostName))
                  }
                  disabled={view === 'history' ? historyRows.length === 0 : connections.length === 0}
                >
                  Download CSV
                </Button>
              </div>
            </header>

            <div className={styles.toolbar}>
              {preserve ? (
                <div className={styles.views} role="group" aria-label="View">
                  <button type="button" aria-pressed={view === 'open'} onClick={() => setView('open')}>
                    Open now
                  </button>
                  <button type="button" aria-pressed={view === 'history'} onClick={() => setView('history')}>
                    History ({history.entries.size})
                  </button>
                </div>
              ) : null}
              <label className={styles.field}>
                Find
                <input
                  type="search"
                  value={filters.find}
                  onChange={(e) => setFilters((f) => ({ ...f, find: e.target.value }))}
                  placeholder="Program, address, port, user…"
                  spellCheck={false}
                />
              </label>
              <label className={styles.field}>
                Direction
                <select value={filters.direction} onChange={(e) => setFilters((f) => ({ ...f, direction: e.target.value as ConnectionFilters['direction'] }))}>
                  <option value="all">In and out</option>
                  <option value="out">Out: it connected</option>
                  <option value="in">In: to its services</option>
                </select>
              </label>
              <Checkbox label="Hide loopback" checked={filters.hideLoopback} onChange={(e) => setFilters((f) => ({ ...f, hideLoopback: e.target.checked }))} />
            </div>

            {stopped ? <Alert variant="info">Stopped at {timeFormat.format(new Date(snapshot.atUtc))}. What’s shown is the last reading; Start again to read the host.</Alert> : null}
            {phase.kind === 'ended' && !stopped ? <Alert variant="error">{phase.message}</Alert> : null}
            {notice ? <Alert variant="info">{notice}</Alert> : null}
            {snapshot.problem ? <Alert variant="error">{snapshot.problem}</Alert> : null}
            {!snapshot.root ? (
              <Alert variant="info">
                This login isn’t root and can’t use sudo, so other users’ connections show no program, and connections can’t be closed. Use a root login, or
                save a sudo password on the credential.
              </Alert>
            ) : null}
            {preserve ? (
              <p className={styles.note}>
                History keeps every server seen while this tab is open (closing the tab forgets it). Connections that open and close between two readings aren’t
                seen: a shorter refresh catches more.
              </p>
            ) : null}

            {view === 'open' ? (
              connections.length === 0 ? (
                <p className={styles.empty}>{all.length === 0 ? 'No open connections.' : 'No connections match.'}</p>
              ) : (
                <div className={styles.tableWrap}>
                  <table className={styles.table} aria-label="Open connections">
                    <thead>
                      <tr>
                        <th scope="col">Program</th>
                        <th scope="col">User</th>
                        <th scope="col">Dir</th>
                        <th scope="col">Local</th>
                        <th scope="col">Remote</th>
                        <th scope="col">Service</th>
                        <th scope="col">State</th>
                        <th scope="col" className={styles.numeric}>
                          Recv-Q
                        </th>
                        <th scope="col" className={styles.numeric}>
                          Send-Q
                        </th>
                        <th scope="col" className={styles.numeric}>
                          Open for
                        </th>
                      </tr>
                    </thead>
                    <tbody>
                      {connections.map((c) => (
                        <tr key={c.id} tabIndex={0} onContextMenu={(event) => openMenu(event, c)} onKeyDown={(event) => onRowKeyDown(event, c)}>
                          <td className={styles.programs} title={programsText(c.processes) || undefined}>
                            {c.processes.length > 0 ? programsText(c.processes) : <span className={styles.muted}>—</span>}
                          </td>
                          <td>{c.user ?? <span className={styles.muted}>—</span>}</td>
                          <td>
                            <span className={styles.direction} title={c.direction === 'in' ? 'Came in to a port this host listens on' : 'This host connected out'}>
                              {c.direction === 'in' ? 'IN' : 'OUT'}
                            </span>
                          </td>
                          <td className={styles.mono}>{endpoint(c.localAddress, c.localPort)}</td>
                          <td>{remote(c.remoteAddress, c.remotePort)}</td>
                          <td>
                            {c.service ?? <span className={styles.muted}>{servicePort(c)}</span>}
                            <span className={styles.muted}> · {c.protocol.toUpperCase()}</span>
                          </td>
                          <td className={c.state === 'ESTAB' ? undefined : styles.closing}>{c.state}</td>
                          <td className={`${styles.numeric} ${c.receiveQueue > 0 ? styles.busy : ''}`}>{c.receiveQueue}</td>
                          <td className={`${styles.numeric} ${c.sendQueue > 0 ? styles.busy : ''}`}>{c.sendQueue}</td>
                          <td className={styles.numeric} title={c.openAtStart ? 'Already open when the monitor started' : undefined}>
                            {c.openAtStart ? '≥ ' : ''}
                            {formatAge(readAt - Date.parse(c.firstSeenUtc))}
                          </td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                  <p className={styles.hint}>Right-click a connection (or press Shift+F10) to close it, or to show only its program or address.</p>
                </div>
              )
            ) : historyRows.length === 0 ? (
              <p className={styles.empty}>{history.entries.size === 0 ? 'Nothing yet.' : 'No servers match.'}</p>
            ) : (
              <div className={styles.tableWrap}>
                <table className={styles.table} aria-label="Connection history">
                  <thead>
                    <tr>
                      <th scope="col">Dir</th>
                      <th scope="col">Remote</th>
                      <th scope="col">Service</th>
                      <th scope="col">Programs</th>
                      <th scope="col">Users</th>
                      <th scope="col">First seen</th>
                      <th scope="col">Last seen</th>
                      <th scope="col" className={styles.numeric}>
                        Connections
                      </th>
                      <th scope="col" className={styles.numeric}>
                        Open now
                      </th>
                    </tr>
                  </thead>
                  <tbody>
                    {historyRows.map((e) => (
                      <tr key={e.key}>
                        <td>
                          <span className={styles.direction}>{e.direction === 'in' ? 'IN' : 'OUT'}</span>
                        </td>
                        <td>{remote(e.remoteAddress, e.port)}</td>
                        <td>
                          {e.service ?? <span className={styles.muted}>{e.port}</span>}
                          <span className={styles.muted}> · {e.protocol.toUpperCase()}</span>
                        </td>
                        <td className={styles.programs} title={e.programs.join(', ') || undefined}>
                          {e.programs.length > 0 ? e.programs.join(', ') : <span className={styles.muted}>—</span>}
                        </td>
                        <td>{e.users.length > 0 ? e.users.join(', ') : <span className={styles.muted}>—</span>}</td>
                        <td title={e.openAtStart ? 'Already open when the monitor started' : undefined}>
                          {e.openAtStart ? '≤ ' : ''}
                          {timeFormat.format(new Date(e.firstSeenUtc))}
                        </td>
                        <td>{e.openNow > 0 ? 'Now' : timeFormat.format(new Date(e.lastSeenUtc))}</td>
                        <td className={styles.numeric}>{e.connections}</td>
                        <td className={styles.numeric}>{e.openNow}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </div>
        ) : null}
      </div>

      {menu ? (
        <ContextMenu
          label={`Actions for ${endpoint(menu.connection.remoteAddress, menu.connection.remotePort)}`}
          entries={menuEntries(menu.connection)}
          x={menu.x}
          y={menu.y}
          onClose={() => setMenu(null)}
        />
      ) : null}

      {closing ? (
        <Dialog
          title="Close this connection?"
          onClose={() => !closeBusy && setClosing(null)}
          footer={
            <>
              <Button variant="secondary" onClick={() => setClosing(null)} disabled={closeBusy}>
                Cancel
              </Button>
              <Button variant="danger" onClick={() => close(closing)} loading={closeBusy}>
                Close connection
              </Button>
            </>
          }
        >
          <dl className={styles.details}>
            <dt>Program</dt>
            <dd>{programsText(closing.processes) || '—'}</dd>
            <dt>User</dt>
            <dd>{closing.user ?? '—'}</dd>
            <dt>Local</dt>
            <dd>{endpoint(closing.localAddress, closing.localPort)}</dd>
            <dt>Remote</dt>
            <dd>
              {endpoint(closing.remoteAddress, closing.remotePort)}
              {hostName(closing.remoteAddress) ? ` · ${hostName(closing.remoteAddress)}` : ''}
            </dd>
            <dt>Service</dt>
            <dd>{closing.service ?? servicePort(closing)}</dd>
          </dl>
          <p>
            The host’s kernel resets the connection (ss -K). Both programs see it drop at once; most reconnect on their own, but work in progress on it is
            lost.
          </p>
          {closeError ? <Alert variant="error">{closeError}</Alert> : null}
        </Dialog>
      ) : null}
    </div>
  )
}
