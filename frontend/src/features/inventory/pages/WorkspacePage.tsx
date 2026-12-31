import { lazy, Suspense, useEffect, useMemo, useRef, useState } from 'react'
import { useSearchParams } from 'react-router'
import { Alert } from '../../../components/ui/Alert'
import { Button } from '../../../components/ui/Button'
import { ContextMenu } from '../../../components/ui/ContextMenu'
import { Spinner } from '../../../components/ui/Spinner'
import { toFormErrors } from '../../../lib/formErrors'
import { useHotkeys } from '../../../lib/hotkeys'
import { accountApi } from '../../account/api/accountApi'
import { healthApi, hostsApi } from '../api/inventoryApi'
import { BulkEditPanel } from '../components/BulkEditPanel'
import { GroupByPicker } from '../components/GroupByPicker'
import { GuestTaskDialog } from '../components/GuestTaskDialog'
import { MigrateDialog } from '../components/MigrateDialog'
import { HostDetails } from '../components/HostDetails'
import { HostEditor } from '../components/HostEditor'
import { HostTree, type SelectMode } from '../components/HostTree'
import { ImportHostsDialog } from '../components/ImportHostsDialog'
import { NetworkScanDialog } from '../components/NetworkScanDialog'
import { ScanDialog } from '../components/ScanDialog'
import {
  buildTree,
  decodeGroupKey,
  encodeGroupKey,
  sortHosts,
  tagNames,
  tagValues,
  type GroupKey,
  type HostSort,
  type TreeGroup,
  type TreeNode,
} from '../grouping'
import { CredentialPromptDialog } from '../../terminal/components/CredentialPromptDialog'
import type { VirtualMachine } from '../../terminal/kvm'
import type { RemoteSession } from '../../terminal/types'
import { useResource } from '../hooks/useResource'
import { withInheritedTags } from '../inheritance'
import {
  connectMenuEntries,
  credentialNeedsPassword,
  defaultConnection,
  directWebUrl,
  hostMenuEntries,
  IDRAC_MODES,
  guestId,
  serviceLabel,
  oracleServiceLabel,
  sqlInstanceLabel,
  WEB_PROTOCOLS,
  type HostMenuActions,
  type GuestTask,
  type GuestVia,
  type ConnectMode,
  type IdracMode,
} from '../hostMenu'
import { matchesSearch, parseSearch, tagSearchTerm } from '../search'
import {
  formatAccount,
  hostHealth,
  type Host,
  type HostCredential,
  type HostTag,
  type InternalScanLogin,
  type ServiceCheck,
  type ServiceProtocol,
} from '../types'
import { useAuth } from '../../auth/context'
import { isAdministrator } from '../../auth/types'
import styles from './WorkspacePage.module.css'

const NEW_HOST = 'new'
const DETAILS_TAB = 'details'
const EMPTY_GROUP_BY: string[] = []
/** How long typing must pause before the tree is searched. */
const SEARCH_DELAY_MS = 1000
let nextSessionId = 1

// xterm.js is large; load it on the first connection rather than with the page.
const SshTerminal = lazy(() => import('../../terminal/components/SshTerminal').then((m) => ({ default: m.SshTerminal })))
const WebSession = lazy(() => import('../../terminal/components/WebSession').then((m) => ({ default: m.WebSession })))
const DesktopSession = lazy(() => import('../../terminal/components/DesktopSession').then((m) => ({ default: m.DesktopSession })))
const VirtualMachinesView = lazy(() =>
  import('../../terminal/components/VirtualMachinesView').then((m) => ({ default: m.VirtualMachinesView })),
)
const SpiceConsole = lazy(() => import('../../terminal/components/SpiceConsole').then((m) => ({ default: m.SpiceConsole })))
const VncConsole = lazy(() => import('../../terminal/components/VncConsole').then((m) => ({ default: m.VncConsole })))
const KvmVmConsole = lazy(() => import('../../terminal/components/KvmVmConsole').then((m) => ({ default: m.KvmVmConsole })))
const FileBrowser = lazy(() => import('../../terminal/components/FileBrowser').then((m) => ({ default: m.FileBrowser })))
const StorageView = lazy(() => import('../../terminal/components/StorageView').then((m) => ({ default: m.StorageView })))
const EventLogView = lazy(() => import('../../terminal/components/EventLogView').then((m) => ({ default: m.EventLogView })))
const JournalView = lazy(() => import('../../terminal/components/JournalView').then((m) => ({ default: m.JournalView })))
const SelinuxView = lazy(() => import('../../terminal/components/SelinuxView').then((m) => ({ default: m.SelinuxView })))
const ConnectionMonitorView = lazy(() => import('../../terminal/components/ConnectionMonitorView').then((m) => ({ default: m.ConnectionMonitorView })))
const IdracView = lazy(() => import('../../terminal/components/IdracView').then((m) => ({ default: m.IdracView })))
const DatabaseView = lazy(() => import('../../databases/components/DatabaseView').then((m) => ({ default: m.DatabaseView })))
const RpcSession = lazy(() => import('../../terminal/components/RpcSession').then((m) => ({ default: m.RpcSession })))
const SORTS: { value: HostSort; label: string }[] = [
  { value: 'name', label: 'Name' },
  { value: 'address', label: 'Address' },
  { value: 'updated', label: 'Recently updated' },
]

/** Saved or deleted hosts applied on top of the last fetched list, so edits show instantly. */
interface LocalChanges {
  basedOn: Host[] | undefined
  hosts: Host[]
}

/** What a session on a service opens: for an iDRAC, one of its modes or its web interface. */
type OpenMode = ConnectMode | 'web'

/** Which session view a service opens in. An iDRAC opens its console unless asked for something else. */
function sessionProtocol(protocol: ServiceProtocol, mode?: OpenMode): RemoteSession['protocol'] {
  if (WEB_PROTOCOLS.has(protocol) || mode === 'web') {
    return 'web'
  }
  if (mode === 'files') {
    return 'sftp'
  }
  if (mode === 'storage') {
    return 'storage'
  }
  if (mode === 'eventlog') {
    return 'eventlog'
  }
  if (mode === 'journal' || mode === 'selinux' || mode === 'connections') {
    return mode
  }
  if (protocol === 'Idrac') {
    // RACADM is the iDRAC's SSH command line.
    return mode === 'overview' ? 'idrac' : mode === 'racadm' ? 'ssh' : 'idracconsole'
  }
  if (protocol === 'Ssms') {
    return 'mssql'
  }
  if (protocol === 'Oracle') {
    return 'oracle'
  }
  if (protocol === 'Ase') {
    return 'ase'
  }
  if (protocol === 'RepServer') {
    return 'rs'
  }
  return protocol === 'Telnet' ? 'telnet' : protocol === 'Rdp' ? 'rdp' : protocol === 'Vnc' ? 'vnc' : protocol === 'Kvm' ? 'kvm' : protocol === 'Rpc' ? 'rpc' : 'ssh'
}

/** Host ids in the order the tree shows them (skipping collapsed groups), each once. */
function visibleHostOrder(nodes: TreeNode[], collapsed: ReadonlySet<string>, into: string[] = []): string[] {
  for (const node of nodes) {
    if (node.type === 'host') {
      if (!into.includes(node.host.id)) {
        into.push(node.host.id)
      }
    } else if (!collapsed.has(node.id)) {
      visibleHostOrder(node.children, collapsed, into)
    }
  }
  return into
}

function findGroup(nodes: TreeNode[], id: string): TreeGroup | undefined {
  for (const node of nodes) {
    if (node.type === 'group') {
      const found = node.id === id ? node : findGroup(node.children, id)
      if (found) {
        return found
      }
    }
  }
  return undefined
}

/** Every group's id, nested ones included. */
function allGroupIds(nodes: TreeNode[]): string[] {
  return nodes.flatMap((node) => (node.type === 'group' ? [node.id, ...allGroupIds(node.children)] : []))
}

/** Every host under a group, collapsed or not. */
function groupHostIds(group: TreeGroup): string[] {
  return [...new Set(group.children.flatMap((child) => (child.type === 'host' ? [child.host.id] : groupHostIds(child))))]
}

interface MenuState {
  hostId: string
  x: number
  y: number
  /** Only the Connect entries (from the details panel's Connect button). */
  connectOnly?: boolean
}

/**
 * The single-page workspace: a searchable, groupable host tree on the left; on the right, the
 * selected host's details (or editor) and a tab per open terminal session. Right-click a host
 * for Connect > service > credential. View state lives in the URL, e.g.
 * `/?group=site&group=role&q=env:prod&host=<id>`, so views can be bookmarked; sessions do not.
 *
 * It stays mounted while another page is showing (`visible` is false), so sessions keep running.
 * Meanwhile it leaves the address, the keyboard and the server's health checks to that page.
 */
const SIDEBAR_HIDDEN_KEY = 'nkeeper.workspace.sidebarHidden'

export function WorkspacePage({ visible }: { visible: boolean }) {
  const [urlParams, setParams] = useSearchParams()
  const { user } = useAuth()
  const admin = isAdministrator(user)
  const resource = useResource((signal) => hostsApi.list(signal))
  // Service health, refreshed every minute (the server checks every few minutes).
  const health = useResource((signal) => healthApi.list(signal))
  const reloadHealth = health.reload
  const reloadHosts = resource.reload
  const visibleRef = useRef(visible)
  useEffect(() => {
    if (!visible) {
      return
    }
    const timer = setInterval(reloadHealth, 60_000)
    return () => clearInterval(timer)
  }, [visible, reloadHealth])
  // Back from another page, where hosts may have changed.
  useEffect(() => {
    if (visible && !visibleRef.current) {
      reloadHosts()
      reloadHealth()
    }
    visibleRef.current = visible
  }, [visible, reloadHosts, reloadHealth])
  const checksByHost = useMemo(() => {
    const byHost = new Map<string, ServiceCheck[]>()
    for (const check of health.data ?? []) {
      byHost.set(check.hostId, [...(byHost.get(check.hostId) ?? []), check])
    }
    return byHost
  }, [health.data])
  const healthByHost = useMemo(
    () => new Map([...checksByHost].flatMap(([id, checks]) => (hostHealth(checks) ? [[id, hostHealth(checks)!] as const] : []))),
    [checksByHost],
  )
  const [wakeNotice, setWakeNotice] = useState<{ text: string; error: boolean } | null>(null)
  const [local, setLocal] = useState<LocalChanges>({ basedOn: undefined, hosts: [] })
  const [collapsed, setCollapsed] = useState<ReadonlySet<string>>(new Set())
  const [sessions, setSessions] = useState<RemoteSession[]>([])
  const [activeTab, setActiveTab] = useState(DETAILS_TAB)
  // Wide screens can hide the host list to give the panel the whole width; remembered in this browser.
  const [sidebarHidden, setSidebarHidden] = useState(() => {
    try {
      return localStorage.getItem(SIDEBAR_HIDDEN_KEY) === '1'
    } catch {
      return false
    }
  })
  function toggleSidebar(hidden: boolean) {
    setSidebarHidden(hidden)
    try {
      localStorage.setItem(SIDEBAR_HIDDEN_KEY, hidden ? '1' : '0')
    } catch {
      // Not remembered; it still applies now.
    }
  }
  // The other pages' addresses aren't this view's: it keeps the last one of its own until it's back.
  const [shown, setShown] = useState({ visible, params: urlParams })
  const [menu, setMenu] = useState<MenuState | null>(null)
  /** Asking for a login: to connect, or for an internal scan. `account` prefills a credential without a secret. */
  const [prompt, setPrompt] = useState<{
    host: Host
    serviceIndex: number
    account?: HostCredential
    purpose: 'connect' | 'scan'
    mode?: ConnectMode
    /** A VM whose console opens (or task runs) through `host`, its hypervisor. */
    vm?: { host: Host; via: GuestVia; task?: GuestTask; terminal?: boolean }
  } | null>(null)
  /** Tasks ▸ Proxmox / KVM: an action on a VM through its hypervisor's service. */
  const [guestTask, setGuestTask] = useState<{
    vm: Host
    node: Host
    serviceIndex: number
    via: GuestVia
    task: GuestTask
    credentialId?: string
    oneOff?: { username: string; password: string; domain?: string }
  } | null>(null)
  const [scan, setScan] = useState<{ host: Host; kind: 'internal' | 'external'; login?: InternalScanLogin } | null>(null)
  const [importing, setImporting] = useState(false)
  const [scanningNetwork, setScanningNetwork] = useState(false)
  /** Hosts selected together for bulk changes; two or more replace the details with the bulk panel. */
  const [bulk, setBulk] = useState<ReadonlySet<string>>(new Set())
  /** Where a Shift+click range starts. */
  const [anchor, setAnchor] = useState<string | null>(null)
  const [groupMenu, setGroupMenu] = useState<{ groupId: string; x: number; y: number } | null>(null)
  /** A host the Delete key asked to delete: its details ask for confirmation. */
  const [pendingDelete, setPendingDelete] = useState<string | null>(null)
  const searchRef = useRef<HTMLInputElement>(null)
  const treeRef = useRef<HTMLDivElement>(null)
  const tabsRef = useRef<HTMLDivElement>(null)
  const [savedPreferences, setSavedPreferences] = useState<{
    userId: string
    groupBy: string[]
    sort: HostSort
  } | null>(null)
  const [preferencesError, setPreferencesError] = useState<string | null>(null)
  const preferenceSave = useRef<Promise<void>>(Promise.resolve())

  if (shown.visible !== visible || (visible && shown.params !== urlParams)) {
    // A link from another page (a report's host) to a different view: show that, not a session.
    if (visible && !shown.visible && urlParams.toString() !== shown.params.toString()) {
      setActiveTab(DETAILS_TAB)
      setBulk(new Set())
    }
    setShown({ visible, params: visible ? urlParams : shown.params })
  }
  const params = visible ? urlParams : shown.params
  const shownTab = visible ? activeTab : null

  const fetchedRef = useRef(resource.data)
  useEffect(() => {
    fetchedRef.current = resource.data
  }, [resource.data])
  const loadedHosts = local.basedOn !== undefined && local.basedOn === resource.data ? local.hosts : resource.data
  // VMs inherit tags from the hosts they run on: worked out again whenever a host changes.
  const allHosts = useMemo(() => (loadedHosts ? withInheritedTags(loadedHosts) : loadedHosts), [loadedHosts])
  const query = params.get('q') ?? ''
  // What's typed in the search box; it reaches the URL (and filters the tree) once typing pauses.
  const [search, setSearch] = useState({ text: query, seen: query })
  const searchTimer = useRef<ReturnType<typeof setTimeout>>(undefined)
  if (search.seen !== query) {
    // The URL's search changed (typing paused, a tag chip, Clear, back and forward): show it.
    setSearch({ text: query, seen: query })
  }
  useEffect(() => () => clearTimeout(searchTimer.current), [])
  // Closing the browser tab (a stray Ctrl+W in a terminal, which the browser keeps for itself) asks first.
  const hasSessions = sessions.length > 0
  useEffect(() => {
    if (!hasSessions) {
      return
    }
    const warn = (event: BeforeUnloadEvent) => event.preventDefault()
    window.addEventListener('beforeunload', warn)
    return () => window.removeEventListener('beforeunload', warn)
  }, [hasSessions])
  const savedGroupBy =
    savedPreferences && savedPreferences.userId === user?.id ? savedPreferences.groupBy : user?.workspaceGroupBy ?? EMPTY_GROUP_BY
  const savedSort =
    savedPreferences && savedPreferences.userId === user?.id ? savedPreferences.sort : user?.workspaceSort ?? 'name'
  const groupKeys = useMemo(
    () => (params.has('group') ? params.getAll('group').map(decodeGroupKey) : savedGroupBy.map(decodeGroupKey)),
    [params, savedGroupBy],
  )
  const sort = SORTS.find((s) => s.value === params.get('sort'))?.value ?? (params.has('sort') ? 'name' : savedSort)
  const selectedId = params.get('host')
  const editRequested = selectedId === NEW_HOST || params.get('edit') === '1'

  const visibleHosts = useMemo(() => {
    const terms = parseSearch(query)
    return sortHosts((allHosts ?? []).filter((host) => matchesSearch(host, terms)), sort)
  }, [allHosts, query, sort])
  const tree = useMemo(() => buildTree(visibleHosts, groupKeys, allHosts ?? []), [visibleHosts, groupKeys, allHosts])
  const knownTagNames = useMemo(() => tagNames(allHosts ?? []), [allHosts])
  const groupIds = useMemo(() => allGroupIds(tree), [tree])
  const anyExpanded = groupIds.some((id) => !collapsed.has(id))
  const selectedHost = selectedId && selectedId !== NEW_HOST ? allHosts?.find((h) => h.id === selectedId) : undefined
  const cloneId = selectedId === NEW_HOST ? params.get('clone') : null
  const cloneSource = cloneId ? allHosts?.find((h) => h.id === cloneId) : undefined
  // Only administrators add hosts, and only hosts the user may manage can be edited.
  const editing = editRequested && (selectedId === NEW_HOST ? admin : selectedHost?.canManage === true)

  /**
   * Shows what's typed at once, and searches with it after a pause: updating the URL on every
   * keystroke re-renders the whole workspace, and fast typing lost characters.
   */
  function typeSearch(text: string) {
    setSearch((current) => ({ ...current, text }))
    clearTimeout(searchTimer.current)
    searchTimer.current = setTimeout(() => update({ q: text || null }), SEARCH_DELAY_MS)
  }

  /** Updates URL view state. `null` removes a parameter; arrays set repeated parameters. */
  function update(changes: Record<string, string | string[] | null>) {
    if ('q' in changes) {
      clearTimeout(searchTimer.current)
    }
    // Something finishing after the user left (a save, a paused search) mustn't change the page they're on.
    if (!visibleRef.current) {
      return
    }
    setParams(
      (current) => {
        const next = new URLSearchParams(current)
        for (const [key, value] of Object.entries(changes)) {
          next.delete(key)
          for (const item of Array.isArray(value) ? value : value ? [value] : []) {
            next.append(key, item)
          }
        }
        return next
      },
      { replace: true },
    )
  }

  /**
   * Changes build on each other, not on what was on screen when the caller started: applying a
   * scan saves several hosts, one after another, and each must keep the ones before it.
   */
  function applyLocally(change: (hosts: Host[]) => Host[]) {
    const fetched = fetchedRef.current
    setLocal((current) => ({
      basedOn: fetched,
      hosts: change((fetched !== undefined && current.basedOn === fetched ? current.hosts : fetched) ?? []),
    }))
  }

  /** After a scan: hosts, trusted keys and health may have changed on the server, whether or not findings were applied. */
  function reloadAfterScan() {
    reloadHosts()
    reloadHealth()
  }

  function saveWorkspacePreferences(groupBy: string[], nextSort: HostSort) {
    if (!user) {
      return
    }

    setSavedPreferences({ userId: user.id, groupBy, sort: nextSort })
    setPreferencesError(null)
    preferenceSave.current = preferenceSave.current
      .catch(() => undefined)
      .then(() => accountApi.updateWorkspacePreferences(groupBy, nextSort))
      .then((preferences) => {
        setSavedPreferences({ userId: user.id, groupBy: preferences.groupBy, sort: preferences.sort })
      })
      .catch((error: unknown) => setPreferencesError(toFormErrors(error).message))
  }

  function showHost(id: string | null, edit = false) {
    update({ host: id, edit: edit ? '1' : null, clone: null })
    setActiveTab(DETAILS_TAB)
  }

  /** The bulk selection becomes `ids`; one host (or none) is an ordinary selection instead. */
  function selectMany(ids: ReadonlySet<string>) {
    setActiveTab(DETAILS_TAB)
    if (ids.size > 1) {
      setBulk(ids)
      return
    }
    setBulk(new Set())
    const [only] = ids
    showHost(only ?? null)
  }

  /** A click in the tree: open one host, or add to / extend the bulk selection. */
  function selectHost(id: string, mode: SelectMode) {
    const current = bulk.size > 0 ? bulk : new Set(selectedHost ? [selectedHost.id] : [])
    if (mode === 'single' || (mode === 'range' && !(anchor ?? selectedHost?.id))) {
      setAnchor(id)
      selectMany(new Set([id]))
      return
    }
    if (mode === 'toggle') {
      const next = new Set(current)
      if (!next.delete(id)) {
        next.add(id)
      }
      setAnchor(id)
      selectMany(next)
      return
    }
    const order = visibleHostOrder(tree, collapsed)
    const from = order.indexOf((anchor ?? selectedHost?.id)!)
    const to = order.indexOf(id)
    const range = from === -1 || to === -1 ? [id] : order.slice(Math.min(from, to), Math.max(from, to) + 1)
    selectMany(new Set([...current, ...range]))
  }

  /** Opens the editor for a new host prefilled from this one. */
  function cloneHost(host: Host) {
    update({ host: NEW_HOST, edit: null, clone: host.id })
    setActiveTab(DETAILS_TAB)
  }

  function openSession(
    host: Host,
    serviceIndex: number,
    credential?: HostCredential,
    oneOff?: { username: string; password: string; domain?: string },
    mode?: OpenMode,
    useSignIn?: boolean,
  ) {
    const id = `session-${nextSessionId++}`
    const account = credential ? (formatAccount(credential) ?? credential.label) : useSignIn ? user?.signInAccount : oneOff?.username
    const sameHost = sessions.filter((s) => s.hostId === host.id).length
    const service = host.services[serviceIndex]
    const modeLabel =
      mode === 'files'
        ? 'Files'
        : mode === 'storage'
          ? 'Storage'
          : mode === 'eventlog'
            ? 'Event Log Viewer'
            : mode === 'journal'
              ? 'Journal'
              : mode === 'selinux'
                ? 'SELinux'
                : mode === 'connections'
                  ? 'Connection Monitor'
                  : service.protocol === 'Ssms'
                  ? sqlInstanceLabel(service)
                  : service.protocol === 'Oracle'
                    ? oracleServiceLabel(service)
                    : service.protocol !== 'Idrac'
                      ? null
                      : mode === 'web'
                        ? 'Web interface'
                        : IDRAC_MODES[(mode as IdracMode | undefined) ?? 'console'].label
    setSessions((current) => [
      ...current,
      {
        id,
        hostId: host.id,
        protocol: sessionProtocol(service.protocol, mode),
        title: sameHost > 0 ? `${host.name} (${sameHost + 1})` : host.name,
        detail: [serviceLabel(service), modeLabel, account].filter(Boolean).join(' · '),
        request: { hostId: host.id, serviceIndex, credentialId: credential?.id, oneOff, ...(useSignIn ? { useSignIn } : {}) },
      },
    ])
    setActiveTab(id)
  }

  /**
   * Opens a VM host's console through its hypervisor: Proxmox's API, or its libvirt host over SSH
   * (whose VM is looked up first, to open SPICE or VNC). The tab belongs to the VM.
   */
  function openGuestConsole(
    vm: Host,
    hypervisor: Host,
    serviceIndex: number,
    via: GuestVia,
    credential?: HostCredential,
    oneOff?: { username: string; password: string; domain?: string },
  ) {
    const guest = guestId(vm)
    if (!guest) {
      return
    }
    const id = `session-${nextSessionId++}`
    const account = credential ? (formatAccount(credential) ?? credential.label) : oneOff?.username
    setSessions((current) => [
      ...current,
      {
        id,
        hostId: vm.id,
        protocol: via === 'proxmox' ? 'pvevnc' : 'kvmvm',
        title: vm.name,
        detail: [via === 'proxmox' ? 'Proxmox console' : 'KVM console', hypervisor.name, account].filter(Boolean).join(' · '),
        request: { hostId: hypervisor.id, serviceIndex, credentialId: credential?.id, oneOff, vm: { id: guest.id, name: vm.name } },
      },
    ])
    setActiveTab(id)
  }

  /** Opens a Proxmox guest's terminal: SSH to its node, which enters the guest (`pct enter`). The tab belongs to the guest. */
  function openGuestTerminal(vm: Host, node: Host, serviceIndex: number, credential?: HostCredential, oneOff?: { username: string; password: string; domain?: string }) {
    const guest = guestId(vm)
    if (guest?.via !== 'proxmox') {
      return
    }
    const id = `session-${nextSessionId++}`
    const account = credential ? (formatAccount(credential) ?? credential.label) : oneOff?.username
    setSessions((current) => [
      ...current,
      {
        id,
        hostId: vm.id,
        protocol: 'ssh',
        title: vm.name,
        detail: ['Proxmox terminal', node.name, account].filter(Boolean).join(' · '),
        request: { hostId: node.id, serviceIndex, credentialId: credential?.id, oneOff, proxmoxGuest: Number(guest.id) },
      },
    ])
    setActiveTab(id)
  }

  /** A libvirt VM's console tab, once its display is known: SPICE (one at a time) or VNC. */
  function showKvmConsole(sessionId: string, display: 'spice' | 'vnc') {
    const protocol = display === 'vnc' ? 'vmvnc' : 'spice'
    setSessions((current) =>
      current
        .filter((s) => s.id === sessionId || protocol !== 'spice' || s.protocol !== 'spice')
        .map((s) => (s.id === sessionId ? { ...s, protocol } : s)),
    )
  }

  /** Opens a VM's console from a KVM host's tab, with the same login. */
  function openConsole(source: RemoteSession, vm: VirtualMachine) {
    const id = `session-${nextSessionId++}`
    const protocol = vm.display === 'vnc' ? 'vmvnc' : 'spice'
    // spice-html5 gives its canvases page-wide IDs, so one SPICE console is open at a time: it replaces the last.
    setSessions((current) => [
      ...current.filter((s) => protocol !== 'spice' || s.protocol !== 'spice'),
      {
        id,
        hostId: source.hostId,
        protocol,
        title: vm.name,
        detail: `Console · ${source.title}`,
        request: { ...source.request, vm: { id: vm.id, name: vm.name } },
      },
    ])
    setActiveTab(id)
  }

  /** Opens an iDRAC's console, RACADM or web interface from its status tab, with the same login. */
  function openFromIdrac(source: RemoteSession, mode: OpenMode) {
    const host = allHosts?.find((h) => h.id === source.hostId)
    if (!host) {
      return
    }
    const credential = host.credentials.find((c) => c.id === source.request.credentialId)
    openSession(host, source.request.serviceIndex, credential, source.request.oneOff, mode)
  }

  /** Closes a session tab, returning the tab shown after it. */
  function closeSession(id: string): string {
    const index = sessions.findIndex((s) => s.id === id)
    const remaining = sessions.filter((s) => s.id !== id)
    setSessions(remaining)
    if (activeTab !== id) {
      return activeTab
    }
    const next = remaining[Math.min(index, remaining.length - 1)]?.id ?? DETAILS_TAB
    setActiveTab(next)
    return next
  }

  /** The tree's Tab stop: the focused or selected row, else the first. */
  function focusTree() {
    const tree = treeRef.current
    ;(tree?.querySelector<HTMLElement>('[data-tree-row][tabindex="0"]') ?? tree?.querySelector<HTMLElement>('[data-tree-row]'))?.focus()
  }

  /** After the view under the focus went away (saved, cancelled, deleted): back to the tree. */
  function refocusTree() {
    requestAnimationFrame(() => {
      if (!document.activeElement || document.activeElement === document.body) {
        focusTree()
      }
    })
  }

  /** Shows a tab from the keyboard. Focus goes with it: to its tab, unless the view took focus itself. */
  function showTab(id: string) {
    if (document.fullscreenElement) {
      void document.exitFullscreen()
    }
    setActiveTab(id)
    requestAnimationFrame(() => {
      const focused = document.activeElement
      if (!focused || focused === document.body || focused.closest('[hidden]')) {
        tabsRef.current?.querySelector<HTMLElement>(`[data-tab-id="${id}"]`)?.focus()
      }
    })
  }

  /** Alt+PageUp/PageDown: the previous or next tab, Details first. */
  function stepTab(step: 1 | -1) {
    const ids = [DETAILS_TAB, ...sessions.map((s) => s.id)]
    const index = Math.max(0, ids.indexOf(activeTab))
    showTab(ids[(index + step + ids.length) % ids.length])
  }

  /** The Delete key in the tree: show the host and ask, as its Delete button would. */
  function askToDelete(id: string) {
    if (allHosts?.find((h) => h.id === id)?.canManage) {
      setBulk(new Set())
      showHost(id)
      setPendingDelete(id)
    }
  }

  const menuActions: HostMenuActions = {
    connect: (host, serviceIndex, credential, mode) => openSession(host, serviceIndex, credential, undefined, mode),
    connectWithPrompt: (host, serviceIndex, account, mode) => setPrompt({ host, serviceIndex, account, purpose: 'connect', mode }),
    connectWithoutLogin: (host, serviceIndex) => openSession(host, serviceIndex),
    connectWeb: (host, serviceIndex) => openSession(host, serviceIndex, undefined, undefined, 'web'),
    signIn: user?.signInAccount
      ? { account: user.signInAccount, connect: (host, serviceIndex) => openSession(host, serviceIndex, undefined, undefined, undefined, true) }
      : undefined,
    // Called from the menu click itself, so the browser allows the new tab.
    openDirect: (host, serviceIndex) => void window.open(directWebUrl(host, host.services[serviceIndex]), '_blank', 'noopener,noreferrer'),
    edit: (host) => showHost(host.id, true),
    copyText: (text) => void navigator.clipboard?.writeText(text),
    wake: (host) =>
      void hostsApi.wake(host.id).then(
        () => setWakeNotice({ text: `Wake-on-LAN sent to ${host.name} (${host.macAddress}).`, error: false }),
        (err: unknown) => setWakeNotice({ text: toFormErrors(err).message ?? 'The Wake-on-LAN packet couldn’t be sent.', error: true }),
      ),
    scanInternal: (host, serviceIndex, credential) =>
      credential && !credentialNeedsPassword(credential, host.services[serviceIndex].protocol)
        ? setScan({ host, kind: 'internal', login: { serviceIndex, credentialId: credential.id } })
        : setPrompt({ host, serviceIndex, account: credential, purpose: 'scan' }),
    scanExternal: (host) => setScan({ host, kind: 'external' }),
    guests: {
      hypervisorOf: (vm) => (vm.hypervisorId ? allHosts?.find((h) => h.id === vm.hypervisorId) : undefined),
      openConsole: (vm, hypervisor, serviceIndex, via, credential, ask) =>
        ask
          ? setPrompt({ host: hypervisor, serviceIndex, account: credential, purpose: 'connect', vm: { host: vm, via } })
          : openGuestConsole(vm, hypervisor, serviceIndex, via, credential),
      openTerminal: (vm, node, serviceIndex, credential, ask) =>
        ask
          ? setPrompt({ host: node, serviceIndex, account: credential, purpose: 'connect', vm: { host: vm, via: 'proxmox', terminal: true } })
          : openGuestTerminal(vm, node, serviceIndex, credential),
      runTask: (vm, node, serviceIndex, via, task, credential, ask) =>
        ask
          ? setPrompt({ host: node, serviceIndex, account: credential, purpose: 'connect', vm: { host: vm, via, task } })
          : setGuestTask({ vm, node, serviceIndex, via, task, credentialId: credential?.id }),
    },
  }

  /** After a migration: the VM now runs on `hypervisor` (when NKeeper has it, and the user may change the VM). */
  function recordMove(vm: Host, hypervisor: Host | undefined) {
    if (!vm.canManage || !hypervisor || hypervisor.id === vm.hypervisorId) {
      return
    }
    hostsApi
      .linkVirtualMachines([{ guestId: vm.id, hypervisorId: hypervisor.id, ...(vm.virtualMachineId ? { virtualMachineId: vm.virtualMachineId } : {}) }])
      .then(resource.reload, () => resource.reload())
  }

  /** Double-click: connect with the first SSH service and credential, or ask for one. */
  function connectWithDefaults(hostId: string) {
    const host = allHosts?.find((h) => h.id === hostId)
    const connection = host ? defaultConnection(host) : null
    if (!host || !connection) {
      showHost(hostId)
    } else if (WEB_PROTOCOLS.has(host.services[connection.serviceIndex].protocol)) {
      openSession(host, connection.serviceIndex)
    } else if (connection.credential && !credentialNeedsPassword(connection.credential, host.services[connection.serviceIndex].protocol)) {
      openSession(host, connection.serviceIndex, connection.credential)
    } else if (!connection.credential && host.services[connection.serviceIndex].protocol === 'Rdp' && user?.signInAccount) {
      // No saved login for this desktop: the user's own domain sign-in rather than a prompt.
      openSession(host, connection.serviceIndex, undefined, undefined, undefined, true)
    } else if (host.services[connection.serviceIndex].protocol === 'Telnet') {
      // No saved login: the device asks for it in the terminal.
      openSession(host, connection.serviceIndex)
    } else {
      setPrompt({ host, serviceIndex: connection.serviceIndex, account: connection.credential ?? undefined, purpose: 'connect' })
    }
  }

  function handleSaved(saved: Host) {
    applyLocally((hosts) => [...hosts.filter((h) => h.id !== saved.id), saved])
    showHost(saved.id)
    refocusTree()
  }

  function handleChanged(changed: Host) {
    applyLocally((hosts) => hosts.map((h) => (h.id === changed.id ? changed : h)))
  }

  function handleDeleted(id: string) {
    applyLocally((hosts) => hosts.filter((h) => h.id !== id))
    update({ host: null, edit: null })
    refocusTree()
  }

  function filterByTag(tag: HostTag) {
    update({ q: tagSearchTerm(tag.name, tag.value) })
  }

  function toggleGroup(id: string) {
    setCollapsed((current) => {
      const next = new Set(current)
      if (!next.delete(id)) {
        next.add(id)
      }
      return next
    })
  }

  // On narrow screens one pane shows at a time: the tree, or the details/sessions.
  const bulkHosts = bulk.size > 1 ? (allHosts ?? []).filter((h) => bulk.has(h.id)) : []
  const showingPanel = selectedId !== null || activeTab !== DETAILS_TAB || bulkHosts.length > 1
  const menuHost = menu ? allHosts?.find((h) => h.id === menu.hostId) : undefined
  const singleHost = bulkHosts.length > 1 ? undefined : selectedHost

  useHotkeys(!visible ? [] : [
    // Work in a terminal or remote desktop too: the way back out of one.
    { keys: 'Alt+PageDown', run: () => stepTab(1), enabled: hasSessions, inSessions: true },
    { keys: 'Alt+PageUp', run: () => stepTab(-1), enabled: hasSessions, inSessions: true },
    { keys: 'Alt+Shift+W', run: () => showTab(closeSession(activeTab)), enabled: activeTab !== DETAILS_TAB, inSessions: true },
    { keys: 'Alt+Shift+H', run: focusTree, inSessions: true },
    {
      keys: ['Ctrl+K', '/'],
      run: () => {
        searchRef.current?.focus()
        searchRef.current?.select()
      },
    },
    { keys: 'Ctrl+Enter', run: () => connectWithDefaults(singleHost!.id), enabled: singleHost !== undefined },
    { keys: 'Ctrl+E', run: () => showHost(singleHost!.id, true), enabled: singleHost?.canManage === true && !editing },
    { keys: 'Ctrl+D', run: () => cloneHost(singleHost!), enabled: admin && singleHost !== undefined },
    {
      keys: ['Shift+F10', 'ContextMenu'],
      run: () => {
        // Below the host's row in the tree, or at the top of the details.
        const row = treeRef.current?.querySelector(`[data-host-id="${singleHost!.id}"]`)
        const rect = (row ?? document.querySelector('main'))!.getBoundingClientRect()
        setMenu({ hostId: singleHost!.id, x: rect.left + 24, y: row ? rect.bottom : rect.top + 48 })
      },
      enabled: singleHost !== undefined,
    },
    { keys: 'Alt+Shift+N', run: () => showHost(NEW_HOST), enabled: admin },
    { keys: 'Alt+Shift+I', run: () => setImporting(true), enabled: admin },
  ])

  return (
    <div className={`${styles.workspace} ${showingPanel ? styles.panelOpen : ''} ${sidebarHidden ? styles.sidebarHidden : ''}`} hidden={!visible}>
      <aside className={styles.sidebar} aria-label="Host inventory">
        <div className={styles.sidebarHeader}>
          <h1 className={styles.sidebarTitle}>
            Hosts
            {allHosts ? (
              <span className={styles.total}>
                {visibleHosts.length === allHosts.length ? allHosts.length : `${visibleHosts.length} of ${allHosts.length}`}
              </span>
            ) : null}
          </h1>
          <div className={styles.sidebarActions}>
            <button
              type="button"
              className={`${styles.iconButton} ${styles.sidebarToggle}`}
              onClick={() => toggleSidebar(true)}
              aria-label="Hide host list"
              title="Hide host list"
            >
              <svg viewBox="0 0 16 16" width="16" height="16" aria-hidden="true">
                <path d="M10 4 6 8l4 4" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" />
              </svg>
            </button>
            {groupIds.length > 0 ? (
              <button
                type="button"
                className={styles.iconButton}
                onClick={() => setCollapsed(anyExpanded ? new Set(groupIds) : new Set())}
                aria-label={anyExpanded ? 'Collapse all groups' : 'Expand all groups'}
                title={anyExpanded ? 'Collapse all' : 'Expand all'}
              >
                <svg viewBox="0 0 16 16" width="16" height="16" aria-hidden="true">
                  <path
                    d={anyExpanded ? 'M4.5 7 8 3.5 11.5 7M4.5 12.5 8 9l3.5 3.5' : 'M4.5 3.5 8 7l3.5-3.5M4.5 9 8 12.5 11.5 9'}
                    fill="none"
                    stroke="currentColor"
                    strokeWidth="1.5"
                    strokeLinecap="round"
                    strokeLinejoin="round"
                  />
                </svg>
              </button>
            ) : null}
            <button
              type="button"
              className={styles.iconButton}
              onClick={resource.reload}
              aria-label="Refresh hosts"
              title="Refresh"
              disabled={resource.loading}
            >
              <svg viewBox="0 0 16 16" width="16" height="16" aria-hidden="true">
                <path
                  d="M13.5 8a5.5 5.5 0 1 1-1.6-3.9M13.5 2.5v3h-3"
                  fill="none"
                  stroke="currentColor"
                  strokeWidth="1.5"
                  strokeLinecap="round"
                  strokeLinejoin="round"
                />
              </svg>
            </button>
          </div>
        </div>

        {sessions.length > 0 && !showingPanel ? (
          <button type="button" className={styles.sessionsLink} onClick={() => setActiveTab(sessions[sessions.length - 1].id)}>
            {sessions.length} open {sessions.length === 1 ? 'session' : 'sessions'} ›
          </button>
        ) : null}

        {admin ? (
          // Side by side, above the search box.
          <div className={styles.addActions}>
            <Button size="sm" variant="secondary" onClick={() => setImporting(true)} title="Import (Alt+Shift+I)" aria-keyshortcuts="Alt+Shift+I">
              Import
            </Button>
            <Button size="sm" variant="secondary" onClick={() => setScanningNetwork(true)} title="Find the machines on a subnet (a loud network scan)">
              Scan network
            </Button>
            <Button size="sm" onClick={() => showHost(NEW_HOST)} title="New host (Alt+Shift+N)" aria-keyshortcuts="Alt+Shift+N">
              New host
            </Button>
          </div>
        ) : null}

        <div className={styles.controls}>
          <input
            ref={searchRef}
            className={styles.search}
            type="search"
            value={search.text}
            onChange={(event) => typeSearch(event.target.value)}
            // Down goes to the tree; Enter searches at once and goes there too.
            onKeyDown={(event) => {
              if (event.key === 'Enter' || event.key === 'ArrowDown') {
                event.preventDefault()
                if (event.key === 'Enter' && search.text !== query) {
                  update({ q: search.text || null })
                }
                requestAnimationFrame(focusTree)
              }
            }}
            aria-keyshortcuts="Control+K /"
            placeholder="Search, or hostname:web ip:10.0. env:prod"
            aria-label="Search hosts"
            spellCheck={false}
          />
          <GroupByPicker
            value={groupKeys}
            onChange={(keys: GroupKey[]) => {
              setCollapsed(new Set())
              const groupBy = keys.map(encodeGroupKey)
              update({ group: groupBy })
              saveWorkspacePreferences(groupBy, sort)
            }}
            tagNames={knownTagNames}
          />
          <label className={styles.sort}>
            <span>Sort</span>
            <select
              value={sort}
              onChange={(event) => {
                const nextSort = event.target.value as HostSort
                update({ sort: nextSort === 'name' ? null : nextSort })
                saveWorkspacePreferences(groupKeys.map(encodeGroupKey), nextSort)
              }}
            >
              {SORTS.map((s) => (
                <option key={s.value} value={s.value}>
                  {s.label}
                </option>
              ))}
            </select>
          </label>
        </div>
        {preferencesError ? <Alert>{`Couldn’t save your host tree preferences. ${preferencesError}`}</Alert> : null}

        <div ref={treeRef} className={styles.treeScroll}>
          {resource.error && !allHosts ? (
            <div className={styles.sidebarState}>
              <Alert>{toFormErrors(resource.error).message}</Alert>
              <Button variant="secondary" size="sm" onClick={resource.reload}>
                Try again
              </Button>
            </div>
          ) : !allHosts ? (
            <div className={styles.sidebarState}>
              <Spinner label="Loading hosts" />
            </div>
          ) : allHosts.length === 0 ? (
            <p className={styles.sidebarState}>{admin ? 'No hosts yet.' : 'No hosts have been shared with you yet.'}</p>
          ) : visibleHosts.length === 0 ? (
            <div className={styles.sidebarState}>
              <p>No hosts match “{query}”.</p>
              <Button variant="ghost" size="sm" onClick={() => update({ q: null })}>
                Clear search
              </Button>
            </div>
          ) : (
            <HostTree
              nodes={tree}
              selectedHostId={selectedId}
              bulkIds={bulkHosts.length > 1 ? bulk : new Set()}
              collapsed={collapsed}
              onToggle={toggleGroup}
              onSelect={selectHost}
              onActivate={connectWithDefaults}
              onSelectAll={() => selectMany(new Set(visibleHosts.map((h) => h.id)))}
              onClearSelection={() => setBulk(new Set())}
              onDelete={askToDelete}
              onContextMenu={(hostId, x, y) => setMenu({ hostId, x, y })}
              onGroupContextMenu={(groupId, x, y) => setGroupMenu({ groupId, x, y })}
              menuHostId={menu?.hostId ?? null}
              health={healthByHost}
            />
          )}
        </div>
      </aside>

      <main className={styles.main}>
        {sidebarHidden ? (
          <button type="button" className={styles.showSidebar} onClick={() => toggleSidebar(false)} aria-label="Show host list" title="Show host list">
            › Hosts
          </button>
        ) : null}
        {wakeNotice ? (
          <div className={styles.notice}>
            <Alert variant={wakeNotice.error ? 'error' : 'info'}>{wakeNotice.text}</Alert>
            <Button variant="ghost" size="sm" onClick={() => setWakeNotice(null)}>
              Dismiss
            </Button>
          </div>
        ) : null}
        {showingPanel ? (
          <button type="button" className={styles.back} onClick={() => showHost(null)}>
            ‹ All hosts
          </button>
        ) : null}

        {sessions.length > 0 ? (
          <div
            ref={tabsRef}
            className={styles.tabs}
            role="tablist"
            aria-label="Open views"
            aria-keyshortcuts="Alt+PageUp Alt+PageDown"
            // Arrow keys move between tabs; Delete closes a session's.
            onKeyDown={(event) => {
              const tab = event.target instanceof HTMLElement ? event.target.dataset.tabId : undefined
              if (!tab || event.ctrlKey || event.metaKey || event.altKey) {
                return
              }
              const ids = [DETAILS_TAB, ...sessions.map((s) => s.id)]
              const index = ids.indexOf(tab)
              const to =
                event.key === 'ArrowRight' ? ids[(index + 1) % ids.length]
                : event.key === 'ArrowLeft' ? ids[(index - 1 + ids.length) % ids.length]
                : event.key === 'Home' ? ids[0]
                : event.key === 'End' ? ids[ids.length - 1]
                : event.key === 'Delete' && tab !== DETAILS_TAB ? closeSession(tab)
                : null
              if (to) {
                event.preventDefault()
                setActiveTab(to)
                tabsRef.current?.querySelector<HTMLElement>(`[data-tab-id="${to}"]`)?.focus()
              }
            }}
          >
            <button
              type="button"
              role="tab"
              data-tab-id={DETAILS_TAB}
              className={styles.tab}
              aria-selected={activeTab === DETAILS_TAB}
              onClick={() => setActiveTab(DETAILS_TAB)}
            >
              <span className={styles.tabTitle}>{selectedHost?.name ?? 'Details'}</span>
              <span className={styles.tabDetail}>Details</span>
            </button>
            {sessions.map((session) => (
              <div key={session.id} className={`${styles.tabWrap} ${activeTab === session.id ? styles.tabWrapActive : ''}`}>
                <button
                  type="button"
                  role="tab"
                  data-tab-id={session.id}
                  className={styles.tab}
                  aria-selected={activeTab === session.id}
                  onClick={() => setActiveTab(session.id)}
                  onAuxClick={(event) => event.button === 1 && closeSession(session.id)}
                  title={`${session.title} — ${session.detail}`}
                >
                  <span className={styles.tabTitle}>{session.title}</span>
                  <span className={styles.tabDetail}>{session.detail}</span>
                </button>
                <button
                  type="button"
                  className={styles.tabClose}
                  onClick={() => closeSession(session.id)}
                  aria-label={`Close ${session.title}`}
                  title="Close (Alt+Shift+W)"
                >
                  ×
                </button>
              </div>
            ))}
          </div>
        ) : null}

        <div className={styles.view} hidden={activeTab !== DETAILS_TAB}>
          {bulkHosts.length > 1 ? (
            <BulkEditPanel
              key={[...bulk].sort().join(',')}
              selected={bulkHosts}
              hiddenCount={bulkHosts.filter((h) => !visibleHosts.includes(h)).length}
              allHosts={allHosts ?? []}
              knownTagNames={knownTagNames}
              knownTagValues={(name) => tagValues(allHosts ?? [], name)}
              onApplied={(updated) => {
                const byId = new Map(updated.map((h) => [h.id, h]))
                applyLocally((hosts) => hosts.map((h) => byId.get(h.id) ?? h))
              }}
              onClear={() => selectMany(new Set())}
              canAddHosts={admin}
              onScanFinished={reloadAfterScan}
              onScanned={(changed) => applyLocally((hosts) => [...hosts.filter((h) => h.id !== changed.id), changed])}
            />
          ) : editing && (selectedId === NEW_HOST || selectedHost) ? (
            <HostEditor
              key={`${selectedId}:${cloneSource?.id ?? ''}`}
              host={selectedHost ?? null}
              cloneOf={cloneSource}
              onClone={admin && selectedHost ? () => cloneHost(selectedHost) : undefined}
              knownTagNames={knownTagNames}
              knownTagValues={(name) => tagValues(allHosts ?? [], name)}
              allHosts={allHosts ?? []}
              onSaved={handleSaved}
              onCancel={() => {
                update(selectedId === NEW_HOST ? { host: cloneSource?.id ?? null, clone: null } : { edit: null })
                refocusTree()
              }}
            />
          ) : selectedHost ? (
            <HostDetails
              key={selectedHost.id}
              host={selectedHost}
              onEdit={() => update({ edit: '1' })}
              askDelete={pendingDelete === selectedHost.id}
              onDeleteAsked={() => setPendingDelete(null)}
              onDeleted={handleDeleted}
              onTagClick={filterByTag}
              onConnectMenu={(anchor) => setMenu({ hostId: selectedHost.id, x: anchor.left, y: anchor.bottom + 4, connectOnly: true })}
              onChanged={handleChanged}
              allHosts={allHosts ?? []}
              onShowHost={(id) => showHost(id)}
              checks={checksByHost.get(selectedHost.id)}
              onHealthChanged={reloadHealth}
            />
          ) : selectedId && allHosts ? (
            <div className={styles.mainState}>
              <p className={styles.stateTitle}>Host not found</p>
              <p>It may have been deleted. Choose another host from the tree.</p>
            </div>
          ) : (
            <div className={styles.mainState}>
              {allHosts?.length === 0 && admin ? (
                <>
                  <p className={styles.stateTitle}>Your inventory is empty</p>
                  <p>Add your first host, with its services, credentials and tags.</p>
                  <Button onClick={() => showHost(NEW_HOST)}>New host</Button>
                </>
              ) : allHosts?.length === 0 ? (
                <>
                  <p className={styles.stateTitle}>No hosts yet</p>
                  <p>No hosts have been shared with you. Ask an administrator to give you access to the hosts or groups you need.</p>
                </>
              ) : (
                <>
                  <p className={styles.stateTitle}>Select a host</p>
                  <p>
                    Search any field, or one: <code>hostname:-kvma tag:ofs ip:10.0.1.</code>. Tags too (<code>env:prod</code>). Group the tree by any
                    tag, such as site then role.
                  </p>
                </>
              )}
            </div>
          )}
        </div>

        <Suspense
          fallback={
            <div className={styles.mainState}>
              <Spinner label="Loading terminal" />
            </div>
          }
        >
          {sessions.map((session) => (
            session.protocol === 'web' || session.protocol === 'idracconsole' ? (
              <WebSession
                key={session.id}
                session={session}
                active={shownTab === session.id}
                onShowHost={(id) => showHost(id)}
                onEnded={() => closeSession(session.id)}
              />
            ) : session.protocol === 'kvm' ? (
              <VirtualMachinesView
                key={session.id}
                session={session}
                active={shownTab === session.id}
                onShowHost={(id) => showHost(id)}
                onOpenConsole={(vm) => openConsole(session, vm)}
              />
            ) : session.protocol === 'sftp' ? (
              <FileBrowser key={session.id} session={session} active={shownTab === session.id} onShowHost={(id) => showHost(id)} />
            ) : session.protocol === 'mssql' || session.protocol === 'oracle' || session.protocol === 'ase' || session.protocol === 'rs' ? (
              <DatabaseView key={session.id} session={session} engine={session.protocol} active={shownTab === session.id} onShowHost={(id) => showHost(id)} />
            ) : session.protocol === 'storage' ? (
              <StorageView key={session.id} session={session} active={shownTab === session.id} onShowHost={(id) => showHost(id)} />
            ) : session.protocol === 'eventlog' ? (
              <EventLogView key={session.id} session={session} active={shownTab === session.id} onShowHost={(id) => showHost(id)} />
            ) : session.protocol === 'journal' ? (
              <JournalView key={session.id} session={session} active={shownTab === session.id} onShowHost={(id) => showHost(id)} />
            ) : session.protocol === 'selinux' ? (
              <SelinuxView key={session.id} session={session} active={shownTab === session.id} onShowHost={(id) => showHost(id)} />
            ) : session.protocol === 'connections' ? (
              <ConnectionMonitorView key={session.id} session={session} active={shownTab === session.id} hosts={allHosts} onShowHost={(id) => showHost(id)} />
            ) : session.protocol === 'idrac' ? (
              <IdracView
                key={session.id}
                session={session}
                active={shownTab === session.id}
                onShowHost={(id) => showHost(id)}
                onOpen={(mode) => openFromIdrac(session, mode)}
                host={allHosts?.find((h) => h.id === session.hostId)}
                onHostChanged={handleChanged}
              />
            ) : session.protocol === 'kvmvm' ? (
              <KvmVmConsole
                key={session.id}
                session={session}
                active={shownTab === session.id}
                onShowHost={(id) => showHost(id)}
                onDisplay={(display) => showKvmConsole(session.id, display)}
              />
            ) : session.protocol === 'spice' ? (
              <SpiceConsole key={session.id} session={session} active={shownTab === session.id} onShowHost={(id) => showHost(id)} />
            ) : session.protocol === 'vmvnc' || session.protocol === 'pvevnc' ? (
              <VncConsole
                key={session.id}
                session={session}
                active={shownTab === session.id}
                onShowHost={(id) => showHost(id)}
                via={session.protocol === 'pvevnc' ? 'proxmox' : 'kvm'}
              />
            ) : session.protocol === 'rpc' ? (
              <RpcSession key={session.id} session={session} active={shownTab === session.id} onShowHost={(id) => showHost(id)} />
            ) : session.protocol === 'rdp' || session.protocol === 'vnc' ? (
              <DesktopSession
                key={session.id}
                session={session}
                active={shownTab === session.id}
                onShowHost={(id) => showHost(id)}
                onEnded={() => closeSession(session.id)}
              />
            ) : (
              <SshTerminal
                key={session.id}
                session={session}
                active={shownTab === session.id}
                onShowHost={(id) => showHost(id)}
                onEnded={() => closeSession(session.id)}
              />
            )
          ))}
        </Suspense>
      </main>

      {groupMenu ? <GroupMenu tree={tree} state={groupMenu} bulk={bulk} selectedHost={selectedHost} onSelect={selectMany} onClose={() => setGroupMenu(null)} /> : null}

      {menu && menuHost ? (
        <ContextMenu
          label={`Actions for ${menuHost.name}`}
          entries={menu.connectOnly ? connectMenuEntries(menuHost, menuActions) : hostMenuEntries(menuHost, menuActions)}
          x={menu.x}
          y={menu.y}
          onClose={() => setMenu(null)}
        />
      ) : null}

      {prompt ? (
        <CredentialPromptDialog
          target={`${prompt.host.name} · ${serviceLabel(prompt.host.services[prompt.serviceIndex])}`}
          usernameOptional={['Vnc', 'Telnet'].includes(prompt.host.services[prompt.serviceIndex].protocol)}
          initialUsername={prompt.account?.username ?? undefined}
          submitLabel={prompt.purpose === 'scan' ? 'Scan' : undefined}
          usernameHint={prompt.mode === 'eventlog' ? 'For a domain account: DOMAIN\\user' : undefined}
          onConnect={(username, password) => {
            const domain = prompt.account?.domain ?? undefined
            if (prompt.purpose === 'scan') {
              setScan({ host: prompt.host, kind: 'internal', login: { serviceIndex: prompt.serviceIndex, username, password, ...(domain ? { domain } : {}) } })
            } else if (prompt.vm?.task) {
              setGuestTask({
                vm: prompt.vm.host,
                node: prompt.host,
                serviceIndex: prompt.serviceIndex,
                via: prompt.vm.via,
                task: prompt.vm.task,
                oneOff: { username, password, ...(domain ? { domain } : {}) },
              })
            } else if (prompt.vm?.terminal) {
              openGuestTerminal(prompt.vm.host, prompt.host, prompt.serviceIndex, undefined, { username, password, ...(domain ? { domain } : {}) })
            } else if (prompt.vm) {
              openGuestConsole(prompt.vm.host, prompt.host, prompt.serviceIndex, prompt.vm.via, undefined, { username, password, ...(domain ? { domain } : {}) })
            } else {
              openSession(prompt.host, prompt.serviceIndex, undefined, { username, password, ...(domain ? { domain } : {}) }, prompt.mode)
            }
            setPrompt(null)
          }}
          onCancel={() => setPrompt(null)}
        />
      ) : null}
      {guestTask?.task === 'migrate' ? (
        <MigrateDialog {...guestTask} hosts={allHosts ?? []} onMoved={recordMove} onClose={() => setGuestTask(null)} />
      ) : guestTask ? (
        <GuestTaskDialog {...guestTask} onClose={() => setGuestTask(null)} />
      ) : null}
      {scan ? (
        <ScanDialog
          host={scan.host}
          kind={scan.kind}
          login={scan.login}
          canAddHosts={admin}
          onClose={() => {
            setScan(null)
            reloadAfterScan()
          }}
          // A scan can also add hosts (VMs found on a hypervisor), so new ones join the tree.
          onApplied={(changed) => applyLocally((hosts) => [...hosts.filter((h) => h.id !== changed.id), changed])}
        />
      ) : null}
      {importing ? <ImportHostsDialog onClose={() => setImporting(false)} onImported={resource.reload} /> : null}
      {scanningNetwork ? (
        <NetworkScanDialog hostNames={(allHosts ?? []).map((h) => h.name)} onClose={() => setScanningNetwork(false)} onAdded={reloadAfterScan} />
      ) : null}
    </div>
  )
}

interface GroupMenuProps {
  tree: TreeNode[]
  state: { groupId: string; x: number; y: number }
  bulk: ReadonlySet<string>
  selectedHost: Host | undefined
  onSelect: (ids: ReadonlySet<string>) => void
  onClose: () => void
}

/** A group's menu: select its hosts for bulk changes, or add them to the selection. */
function GroupMenu({ tree, state, bulk, selectedHost, onSelect, onClose }: GroupMenuProps) {
  const group = findGroup(tree, state.groupId)
  if (!group) {
    return null
  }
  const ids = groupHostIds(group)
  const current = bulk.size > 0 ? bulk : new Set(selectedHost ? [selectedHost.id] : [])
  const hosts = (n: number) => (n === 1 ? '1 host' : `${n} hosts`)
  return (
    <ContextMenu
      label={`Actions for ${group.label}`}
      entries={[
        { kind: 'header', label: group.label },
        { kind: 'item', label: `Select ${hosts(ids.length)}`, detail: 'For bulk changes', disabled: ids.length === 0, onSelect: () => onSelect(new Set(ids)) },
        {
          kind: 'item',
          label: 'Add to selection',
          detail: hosts(ids.length),
          disabled: current.size === 0 || ids.every((id) => current.has(id)),
          onSelect: () => onSelect(new Set([...current, ...ids])),
        },
      ]}
      x={state.x}
      y={state.y}
      onClose={onClose}
    />
  )
}
