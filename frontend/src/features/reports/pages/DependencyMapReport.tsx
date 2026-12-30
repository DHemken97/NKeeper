import { useEffect, useMemo, useRef, useState, type PointerEvent as ReactPointerEvent } from 'react'
import { Link } from 'react-router'
import { Alert } from '../../../components/ui/Alert'
import { Button } from '../../../components/ui/Button'
import { Checkbox } from '../../../components/ui/Checkbox'
import { ContextMenu } from '../../../components/ui/ContextMenu'
import { Spinner } from '../../../components/ui/Spinner'
import { ApiError } from '../../../lib/api'
import { toFormErrors } from '../../../lib/formErrors'
import { connectionsApi, hostsApi } from '../../inventory/api/inventoryApi'
import { useResource } from '../../inventory/hooks/useResource'
import { useInventoryLimits } from '../../inventory/limits'
import { createLocator } from '../../inventory/locations'
import { parseNetworks } from '../../inventory/networks'
import type { Host } from '../../inventory/types'
import {
  boxEdgePoint,
  buildDependencyGraph,
  connectionsCsv,
  dependentsOf,
  grouper,
  layoutMap,
  NODE_HEIGHT,
  NODE_WIDTH,
  type DependencyEdge,
  type GroupBy,
  type ServiceKind,
} from '../dependencyMap'
import { downloadCsv } from '../download'
import { namedExclusions, readExcluded, storeExcluded } from '../excludedNodes'
import styles from './DependencyMap.module.css'
import reportStyles from './Reports.module.css'

/** Categorical colors, in a fixed order (validated for color-blind separation on light and dark surfaces). */
const LIGHT_COLORS = ['#257de0', '#f47230', '#00b894', '#f2a600', '#ee7fac', '#008a17', '#6a4ce2']
const DARK_COLORS = ['#338ced', '#e76624', '#00a888', '#d28e05', '#e24d8b', '#0aac23', '#9887ef']

const SINCE = [
  { value: 0, label: 'Any time' },
  { value: 7, label: 'Last 7 days' },
  { value: 30, label: 'Last 30 days' },
  { value: 90, label: 'Last 90 days' },
]

const dateFormat = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' })

/** Whether the active color scheme is a light one (schemes set color-scheme on the root element). */
function usesLightScheme(): boolean {
  return typeof window !== 'undefined' && getComputedStyle(document.documentElement).colorScheme.trim() === 'light'
}

/**
 * Reports ▸ Dependency map: what connects to what, from the outgoing connections internal scans recorded.
 * Hosts are boxes, grouped by subnet, VM host, cluster or a tag; arrows go from the client to the
 * service it uses, one color per service. Each service has a checkbox to show or hide its arrows, and
 * right-clicking a box leaves it out of the map (e.g. a monitoring server that connects to everything).
 */
export function DependencyMapReport() {
  const hosts = useResource((signal) => hostsApi.list(signal))
  const connections = useResource((signal) => connectionsApi.list(signal))
  const [groupBy, setGroupBy] = useState<GroupBy>('subnet')
  const [sinceDays, setSinceDays] = useState(0)
  // Null follows the networks scans record (Settings ▸ Limits), so connections recorded before they were
  // set are left out too; typing here changes only this view.
  const [networksText, setNetworksText] = useState<string | null>(null)
  const { connectionNetworks, locationTags } = useInventoryLimits()
  const savedNetworks = connectionNetworks ?? ''
  const shownNetworks = networksText ?? savedNetworks
  const networks = useMemo(() => parseNetworks(shownNetworks), [shownNetworks])
  const [hidden, setHidden] = useState<ReadonlySet<string>>(new Set())
  const [showOutside, setShowOutside] = useState(true)
  const [excluded, setExcluded] = useState<readonly string[]>(readExcluded)
  const [menu, setMenu] = useState<{ id: string; label: string; x: number; y: number } | null>(null)
  const [selected, setSelected] = useState<string | null>(null)
  const [hovered, setHovered] = useState<string | null>(null)
  const [zoom, setZoom] = useState(1)
  const [forgetError, setForgetError] = useState<string | null>(null)
  // The map area's width: groups wrap into rows that fit it (at 100%).
  const [rowWidth, setRowWidth] = useState(1400)
  const colors = useMemo(() => (usesLightScheme() ? LIGHT_COLORS : DARK_COLORS), [])
  // "Last N days" counts from when the page opened.
  const [openedAt] = useState(() => Date.now())

  const locator = useMemo(() => createLocator(hosts.data ?? [], locationTags), [hosts.data, locationTags])
  const graph = useMemo(() => {
    if (!hosts.data || !connections.data) {
      return null
    }
    const since = sinceDays > 0 ? new Date(openedAt - sinceDays * 86_400_000) : null
    return buildDependencyGraph(hosts.data, connections.data, since, networks.networks, new Set(excluded), locator)
  }, [hosts.data, connections.data, sinceDays, openedAt, networks, excluded, locator])

  const tagNames = useMemo(
    () => [...new Set((hosts.data ?? []).flatMap((h) => h.tags.map((t) => t.name)))].filter((n) => n.toLowerCase() !== 'cluster').sort(),
    [hosts.data],
  )

  const view = useMemo(() => {
    if (!graph || !hosts.data) {
      return null
    }
    const edges = graph.edges.filter(
      (e) => !hidden.has(e.serviceKey) && (showOutside || graph.nodes.get(e.to)!.hostId !== null),
    )
    // Only what the shown arrows touch: hiding a service hides the hosts only it connected.
    const used = new Set(edges.flatMap((e) => [e.from, e.to]))
    const nodes = [...graph.nodes.values()].filter((n) => used.has(n.id))
    return { edges, layout: layoutMap(nodes, edges, grouper(groupBy, hosts.data), rowWidth) }
  }, [graph, hosts.data, hidden, showOutside, groupBy, rowWidth])

  const error = hosts.error ?? connections.error
  if (error && (!hosts.data || !connections.data)) {
    return (
      <div className={reportStyles.state}>
        <Alert>{toFormErrors(error).message}</Alert>
      </div>
    )
  }
  if (!graph || !view || !hosts.data) {
    return (
      <div className={reportStyles.state}>
        <Spinner label="Loading the dependency map" />
      </div>
    )
  }

  const hostsById = new Map(hosts.data.map((h) => [h.id, h]))
  const colorOf = (service: ServiceKind | undefined) => (service?.slot != null ? colors[service.slot] : 'var(--color-text-subtle)')
  const servicesByKey = new Map(graph.services.map((s) => [s.key, s]))
  const focus = hovered ?? selected
  const selectedNode = selected ? view.layout.nodes.get(selected) ?? graph.nodes.get(selected) : undefined
  const exclusions = namedExclusions(excluded, hosts.data)
  const networksChanged = networksText !== null && networksText !== savedNetworks
  const filtered = sinceDays > 0 || networksChanged || !showOutside || hidden.size > 0 || exclusions.length > 0
  const knownHosts = [...view.layout.nodes.values()].filter((n) => n.hostId).length

  const reload = () => {
    hosts.reload()
    connections.reload()
  }

  function toggle(key: string, on: boolean) {
    setHidden((current) => {
      const next = new Set(current)
      if (on) {
        next.delete(key)
      } else {
        next.add(key)
      }
      return next
    })
  }

  function changeExcluded(ids: readonly string[]) {
    setExcluded(ids)
    storeExcluded(ids)
  }

  function exclude(id: string) {
    changeExcluded([...excluded.filter((e) => e !== id), id])
    // Its box is gone, so nothing would ever say the pointer left it: the rest of the map would stay faded.
    setSelected(null)
    setHovered(null)
  }

  function clearFilters() {
    setSinceDays(0)
    setNetworksText(null)
    setShowOutside(true)
    setHidden(new Set())
    changeExcluded([])
  }

  async function forget(host: Host) {
    setForgetError(null)
    try {
      await connectionsApi.forget(host.id)
      setSelected(null)
      connections.reload()
    } catch (e) {
      setForgetError(e instanceof ApiError ? e.message : 'The connections couldn’t be forgotten.')
    }
  }

  return (
    <>
      <header className={reportStyles.reportHeader}>
        <div>
          <h2 className={reportStyles.reportTitle}>Dependency map</h2>
          <p className={reportStyles.reportSummary}>
            {knownHosts} {knownHosts === 1 ? 'host' : 'hosts'} · {view.edges.length} of {graph.edges.length} connections shown ·{' '}
            {graph.services.length} {graph.services.length === 1 ? 'service' : 'services'} · from internal scans of Linux hosts
          </p>
        </div>
        <div className={reportStyles.reportActions}>
          <Button size="sm" variant="secondary" onClick={() => downloadCsv('dependency-map.csv', connectionsCsv(view.edges, graph.nodes))} disabled={view.edges.length === 0}>
            Download CSV
          </Button>
          <Button size="sm" variant="secondary" onClick={reload} disabled={hosts.loading || connections.loading}>
            Refresh
          </Button>
        </div>
      </header>

      <div className={styles.filters}>
        <label className={styles.filter}>
          Group by
          <select className={styles.select} value={groupBy} onChange={(e) => setGroupBy(e.target.value as GroupBy)}>
            <option value="subnet">Subnet (/24)</option>
            <option value="vmHost">VM host</option>
            <option value="cluster">Cluster</option>
            {tagNames.map((name) => (
              <option key={name} value={`tag:${name}`}>
                Tag: {name}
              </option>
            ))}
          </select>
        </label>
        <label className={styles.filter}>
          Seen
          <select className={styles.select} value={sinceDays} onChange={(e) => setSinceDays(Number(e.target.value))}>
            {SINCE.map((s) => (
              <option key={s.value} value={s.value}>
                {s.label}
              </option>
            ))}
          </select>
        </label>
        <label className={styles.filter}>
          Networks
          <input
            className={`${styles.select} ${styles.networks}`}
            value={shownNetworks}
            onChange={(e) => setNetworksText(e.target.value)}
            placeholder="All, or e.g. 10.0.0.0/8"
            spellCheck={false}
            aria-invalid={networks.invalid.length > 0 || undefined}
            aria-describedby={networks.invalid.length > 0 ? 'networks-invalid' : undefined}
            title="Show only connections to these networks (CIDR, separated by commas). Starts from the networks scans record, in Settings ▸ Limits."
          />
        </label>
        {networksChanged ? (
          <Button size="sm" variant="secondary" onClick={() => setNetworksText(null)}>
            {savedNetworks ? 'Recorded networks' : 'All networks'}
          </Button>
        ) : null}
        <Checkbox label="Addresses not in NKeeper" checked={showOutside} onChange={(e) => setShowOutside(e.target.checked)} />
        <Button
          size="sm"
          variant="secondary"
          onClick={clearFilters}
          disabled={!filtered}
          title="Show everything again: any time, the usual networks, every service, and the hosts you excluded"
        >
          Clear all filters
        </Button>
        <div className={styles.zoom} role="group" aria-label="Zoom">
          <Button size="sm" variant="secondary" onClick={() => setZoom((z) => Math.max(0.25, z / 1.25))} aria-label="Zoom out">
            −
          </Button>
          <span className={styles.zoomValue}>{Math.round(zoom * 100)}%</span>
          <Button size="sm" variant="secondary" onClick={() => setZoom((z) => Math.min(3, z * 1.25))} aria-label="Zoom in">
            +
          </Button>
        </div>
      </div>

      {exclusions.length > 0 ? (
        <div className={styles.excluded} role="group" aria-label="Excluded from the map">
          <span className={styles.muted}>Excluded</span>
          <ul className={styles.chips}>
            {exclusions.map((e) => (
              <li key={e.id} className={styles.chip}>
                {e.label}
                <button
                  type="button"
                  className={styles.chipRemove}
                  onClick={() => changeExcluded(excluded.filter((id) => id !== e.id))}
                  aria-label={`Show ${e.label} again`}
                  title="Show it again"
                >
                  ×
                </button>
              </li>
            ))}
          </ul>
          <Button size="sm" variant="secondary" onClick={() => changeExcluded([])}>
            Clear excluded
          </Button>
        </div>
      ) : null}

      {networks.invalid.length > 0 ? (
        <p id="networks-invalid" className={styles.networksInvalid} role="status">
          Not networks, so ignored: {networks.invalid.join(', ')}. Enter networks in CIDR form, such as 10.0.0.0/8.
        </p>
      ) : null}

      {graph.edges.length === 0 ? (
        <div className={reportStyles.state}>
          {exclusions.length > 0 ? (
            <p className={styles.empty}>Nothing left to show without the excluded hosts and the other filters. Clear all filters to see every connection.</p>
          ) : (
            <p className={styles.empty}>
              No connections recorded{sinceDays > 0 ? ' in that time' : networks.networks.length > 0 ? ' to those networks' : ' yet'}. Run an internal scan of your Linux hosts and VM hosts (Tasks ▸ Scan, or select
              several and scan them together): each records the connections the host makes, and on a VM host its VMs’ connections too.
            </p>
          )}
        </div>
      ) : (
        <div className={styles.body}>
          <MapCanvas
            view={view}
            zoom={zoom}
            focus={focus}
            selected={selected}
            colorOf={(e) => colorOf(servicesByKey.get(e.serviceKey))}
            onSelect={setSelected}
            onHover={setHovered}
            onMenu={(node, x, y) => setMenu({ id: node.id, label: node.label, x, y })}
            onResize={setRowWidth}
          />
          <aside className={styles.side} aria-label="Services and details">
            {selectedNode ? (
              <Details
                nodeId={selectedNode.id}
                graphEdges={view.edges}
                nodes={graph.nodes}
                host={selectedNode.hostId ? hostsById.get(selectedNode.hostId) : undefined}
                colorOf={(e) => colorOf(servicesByKey.get(e.serviceKey))}
                forgetError={forgetError}
                onForget={forget}
                onExclude={() => exclude(selectedNode.id)}
                onClose={() => setSelected(null)}
              />
            ) : null}
            <fieldset className={styles.services}>
              <legend className={styles.sideTitle}>Services</legend>
              <div className={styles.serviceActions}>
                <Button size="sm" variant="secondary" onClick={() => setHidden(new Set())}>
                  All
                </Button>
                <Button size="sm" variant="secondary" onClick={() => setHidden(new Set(graph.services.map((s) => s.key)))}>
                  None
                </Button>
              </div>
              <ul className={styles.serviceList}>
                {graph.services.map((s) => (
                  <li key={s.key} className={styles.service}>
                    <span className={styles.swatch} style={{ background: colorOf(s) }} aria-hidden="true" />
                    <Checkbox label={`${s.label} · ${s.count}`} checked={!hidden.has(s.key)} onChange={(e) => toggle(s.key, e.target.checked)} />
                  </li>
                ))}
              </ul>
              {graph.services.some((s) => s.slot === null) ? (
                <p className={styles.muted}>Past the {graph.services.filter((s) => s.slot !== null).length} busiest, services share one gray: hover an arrow for its port.</p>
              ) : null}
            </fieldset>
          </aside>
        </div>
      )}

      {view.edges.length > 0 ? (
        <details className={styles.table}>
          <summary>Table of the shown connections</summary>
          <div className={reportStyles.tableScroll}>
            <table className={reportStyles.healthTable}>
              <thead>
                <tr>
                  <th scope="col">From</th>
                  <th scope="col">To</th>
                  <th scope="col">Service</th>
                  <th scope="col">Last seen</th>
                  <th scope="col">Times seen</th>
                </tr>
              </thead>
              <tbody>
                {view.edges.map((e) => {
                  const [from, to] = [graph.nodes.get(e.from)!, graph.nodes.get(e.to)!]
                  return (
                    <tr key={e.id}>
                      <td>{from.hostId ? <Link to={`/?host=${from.hostId}`}>{from.label}</Link> : from.label}</td>
                      <td>
                        {to.hostId ? <Link to={`/?host=${to.hostId}`}>{to.label}</Link> : <span className={reportStyles.mono}>{to.label}</span>}
                        {e.via ? <span className={styles.muted}> · its {e.via.label}, {e.via.address}</span> : null}
                        {e.mutual ? <span className={styles.muted}> · both ways</span> : null}
                      </td>
                      <td className={reportStyles.mono}>{servicesByKey.get(e.serviceKey)?.label}</td>
                      <td>{dateFormat.format(new Date(e.lastSeenUtc))}</td>
                      <td>{e.timesSeen}</td>
                    </tr>
                  )
                })}
              </tbody>
            </table>
          </div>
        </details>
      ) : null}

      {menu ? (
        <ContextMenu
          label={`Actions for ${menu.label}`}
          entries={[
            { kind: 'item', label: 'Show details', onSelect: () => setSelected(menu.id) },
            { kind: 'item', label: 'Exclude from the map', onSelect: () => exclude(menu.id) },
          ]}
          x={menu.x}
          y={menu.y}
          onClose={() => setMenu(null)}
        />
      ) : null}
    </>
  )
}

interface MapCanvasProps {
  view: { edges: DependencyEdge[]; layout: ReturnType<typeof layoutMap> }
  zoom: number
  /** The hovered or selected node: its arrows stand out, the rest fade. */
  focus: string | null
  selected: string | null
  colorOf: (edge: DependencyEdge) => string
  onSelect: (id: string | null) => void
  onHover: (id: string | null) => void
  /** A box was right-clicked (or the keyboard's menu key pressed on it), at these viewport coordinates. */
  onMenu: (node: { id: string; label: string }, x: number, y: number) => void
  /** The width the map has, less its margins. */
  onResize: (width: number) => void
}

/** The map: group boxes, arrows and host boxes, in a scrollable area that can be dragged to pan. */
function MapCanvas({ view, zoom, focus, selected, colorOf, onSelect, onHover, onMenu, onResize }: MapCanvasProps) {
  const scroller = useRef<HTMLDivElement>(null)
  useEffect(() => {
    const el = scroller.current
    if (!el || typeof ResizeObserver === 'undefined') {
      return
    }
    // Rounded to 50px, so small changes don't lay the map out again.
    const observer = new ResizeObserver(() => onResize(Math.max(600, Math.floor((el.clientWidth - 48) / 50) * 50)))
    observer.observe(el)
    return () => observer.disconnect()
  }, [onResize])
  const drag = useRef<{ x: number; y: number; left: number; top: number; moved: boolean } | null>(null)
  const { layout, edges } = view
  const margin = 24
  const [width, height] = [layout.width + margin * 2, layout.height + margin * 2]
  const markerColors = [...new Set(edges.map(colorOf))]
  const neighbors = new Set(focus === null ? [] : edges.flatMap((e) => (e.from === focus ? [e.to] : e.to === focus ? [e.from] : [])))

  function onPointerDown(event: ReactPointerEvent<HTMLDivElement>) {
    if (event.button !== 0 || (event.target as Element).closest('[data-node]')) {
      return
    }
    const el = scroller.current!
    drag.current = { x: event.clientX, y: event.clientY, left: el.scrollLeft, top: el.scrollTop, moved: false }
  }

  function onPointerMove(event: ReactPointerEvent<HTMLDivElement>) {
    const start = drag.current
    if (!start) {
      return
    }
    const [dx, dy] = [event.clientX - start.x, event.clientY - start.y]
    if (Math.abs(dx) + Math.abs(dy) > 3) {
      start.moved = true
    }
    scroller.current!.scrollLeft = start.left - dx
    scroller.current!.scrollTop = start.top - dy
  }

  function onPointerUp() {
    // A click on the empty map (not a drag) clears the selection.
    if (drag.current && !drag.current.moved) {
      onSelect(null)
    }
    drag.current = null
  }

  return (
    <div
      ref={scroller}
      className={styles.canvas}
      onPointerDown={onPointerDown}
      onPointerMove={onPointerMove}
      onPointerUp={onPointerUp}
      onPointerLeave={() => (drag.current = null)}
    >
      <svg
        width={width * zoom}
        height={height * zoom}
        viewBox={`${-margin} ${-margin} ${width} ${height}`}
        role="img"
        aria-label={`Dependency map: ${layout.nodes.size} hosts and addresses, ${edges.length} connections. The table below lists them.`}
      >
        <defs>
          {markerColors.map((color, index) => (
            <marker key={color} id={`arrow-${index}`} viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse">
              <path d="M0,0 L10,5 L0,10 z" fill={color} />
            </marker>
          ))}
        </defs>

        {layout.groups.map((g) => (
          <g key={g.label}>
            <rect x={g.x} y={g.y} width={g.width} height={g.height} rx={10} className={styles.group} />
            <text x={g.x + 14} y={g.y + 20} className={styles.groupLabel}>
              {g.label}
            </text>
          </g>
        ))}

        <g>
          {edges.map((e) => {
            const [a, b] = [layout.nodes.get(e.from)!, layout.nodes.get(e.to)!]
            const start = boxEdgePoint(a, b)
            const end = boxEdgePoint(b, a)
            // Arrows both ways between two hosts bend apart instead of lying on top of each other.
            const [mx, my] = [(start.x + end.x) / 2, (start.y + end.y) / 2]
            const [dx, dy] = [end.x - start.x, end.y - start.y]
            const bend = e.mutual ? 0.15 : 0.06
            const control = { x: mx - dy * bend, y: my + dx * bend }
            const lit = focus === null || e.from === focus || e.to === focus
            const color = colorOf(e)
            const path = `M${start.x},${start.y} Q${control.x},${control.y} ${end.x},${end.y}`
            const from = a.label
            const to = b.label
            return (
              <g key={e.id} className={lit ? undefined : styles.faded}>
                <path
                  d={path}
                  fill="none"
                  stroke={color}
                  strokeWidth={focus !== null && lit ? 2.5 : 1.5}
                  strokeOpacity={focus !== null && lit ? 1 : 0.6}
                  markerEnd={`url(#arrow-${markerColors.indexOf(color)})`}
                />
                {/* A wider, invisible line to hover. */}
                <path d={path} fill="none" stroke="transparent" strokeWidth={10} className={styles.edgeHit}>
                  <title>
                    {`${from} → ${to}\n${e.service ?? 'Port'} (${e.port}/${e.transport})${e.via ? `\nTo its ${e.via.label}, ${e.via.address}` : ''}${e.mutual ? '\nThey connect to each other' : ''}\nSeen ${e.timesSeen} ${e.timesSeen === 1 ? 'time' : 'times'}, last ${dateFormat.format(new Date(e.lastSeenUtc))}`}
                  </title>
                </path>
                {focus !== null && lit && Math.hypot(dx, dy) > 120 ? (
                  <text x={control.x} y={control.y} className={styles.edgeLabel} textAnchor="middle">
                    {e.service ?? e.port}
                  </text>
                ) : null}
              </g>
            )
          })}
        </g>

        {[...layout.nodes.values()].map((n) => {
          const known = n.hostId !== null
          const lit = focus === null || n.id === focus || neighbors.has(n.id)
          return (
            <g
              key={n.id}
              data-node
              transform={`translate(${n.x},${n.y})`}
              className={`${styles.node} ${lit ? '' : styles.faded}`}
              tabIndex={0}
              role="button"
              aria-pressed={selected === n.id}
              aria-label={`${n.label}${n.address && n.address !== n.label ? `, ${n.address}` : ''}${known ? '' : ', not in NKeeper'}`}
              onClick={() => onSelect(selected === n.id ? null : n.id)}
              onKeyDown={(event) => {
                if (event.key === 'Enter' || event.key === ' ') {
                  event.preventDefault()
                  onSelect(selected === n.id ? null : n.id)
                }
              }}
              onContextMenu={(event) => {
                event.preventDefault()
                // From the keyboard there may be no pointer position: open it at the box.
                const box = event.currentTarget.getBoundingClientRect()
                const pointer = event.clientX !== 0 || event.clientY !== 0
                onMenu(n, pointer ? event.clientX : box.left, pointer ? event.clientY : box.bottom)
              }}
              onPointerEnter={() => onHover(n.id)}
              onPointerLeave={() => onHover(null)}
              onFocus={() => onHover(n.id)}
              onBlur={() => onHover(null)}
            >
              <rect
                width={NODE_WIDTH}
                height={NODE_HEIGHT}
                rx={8}
                className={`${styles.nodeBox} ${known ? '' : styles.outside} ${selected === n.id ? styles.selectedBox : ''}`}
              />
              <text x={10} y={18} className={styles.nodeLabel}>
                {clip(n.label, 22)}
              </text>
              {n.address && n.address !== n.label ? (
                <text x={10} y={34} className={styles.nodeAddress}>
                  {clip(n.address, 26)}
                </text>
              ) : !known ? (
                <text x={10} y={34} className={styles.nodeAddress}>
                  not in NKeeper
                </text>
              ) : null}
            </g>
          )
        })}
      </svg>
    </div>
  )
}

const clip = (text: string, length: number) => (text.length > length ? `${text.slice(0, length - 1)}…` : text)

interface DetailsProps {
  nodeId: string
  graphEdges: DependencyEdge[]
  nodes: Map<string, { label: string; hostId: string | null; address: string | null }>
  host: Host | undefined
  colorOf: (edge: DependencyEdge) => string
  forgetError: string | null
  onForget: (host: Host) => void
  onExclude: () => void
  onClose: () => void
}

/** The selected host: what it depends on, what depends on it, and what a failure could reach. */
function Details({ nodeId, graphEdges, nodes, host, colorOf, forgetError, onForget, onExclude, onClose }: DetailsProps) {
  const node = nodes.get(nodeId)!
  const outgoing = graphEdges.filter((e) => e.from === nodeId)
  const incoming = graphEdges.filter((e) => e.to === nodeId)
  const affected = dependentsOf(nodeId, graphEdges)
  const name = (id: string) => nodes.get(id)?.label ?? id
  const item = (e: DependencyEdge, other: string) => (
    <li key={e.id}>
      <span className={styles.swatch} style={{ background: colorOf(e) }} aria-hidden="true" />
      {name(other)} <span className={styles.muted}>· {e.service ?? 'port'} {e.port}/{e.transport}</span>
      {e.via ? <span className={styles.muted}> · {e.via.label} {e.via.address}</span> : null}
      {e.mutual ? <span className={styles.muted}> · both ways</span> : null}
    </li>
  )

  return (
    <section className={styles.details} aria-label={`Details of ${node.label}`}>
      <div className={styles.detailsHeader}>
        <h3 className={styles.sideTitle}>{host ? <Link to={`/?host=${host.id}`}>{node.label}</Link> : node.label}</h3>
        <Button size="sm" variant="secondary" onClick={onClose} aria-label="Close details">
          ×
        </Button>
      </div>
      {node.address ? <p className={styles.muted}>{node.address}{host ? '' : ' · not in NKeeper'}</p> : null}
      <h4 className={styles.detailsHeading}>Depends on ({outgoing.length})</h4>
      {outgoing.length > 0 ? <ul className={styles.detailsList}>{outgoing.map((e) => item(e, e.to))}</ul> : <p className={styles.muted}>Nothing shown.</p>}
      <h4 className={styles.detailsHeading}>Used by ({incoming.length})</h4>
      {incoming.length > 0 ? <ul className={styles.detailsList}>{incoming.map((e) => item(e, e.from))}</ul> : <p className={styles.muted}>Nothing shown.</p>}
      {affected.size > 0 ? (
        <p className={styles.impact}>
          If it went down, {affected.size} {affected.size === 1 ? 'host' : 'hosts'} could be affected, directly or through others
          {affected.size <= 8 ? `: ${[...affected].map(name).sort().join(', ')}` : ''}.
        </p>
      ) : null}
      <Button size="sm" variant="secondary" onClick={onExclude}>
        Exclude from the map
      </Button>
      {host?.canManage ? (
        <>
          <Button size="sm" variant="secondary" onClick={() => onForget(host)}>
            Forget its recorded connections
          </Button>
          {forgetError ? <Alert>{forgetError}</Alert> : null}
        </>
      ) : null}
    </section>
  )
}
