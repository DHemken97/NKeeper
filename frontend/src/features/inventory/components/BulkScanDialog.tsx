import { useEffect, useMemo, useRef, useState } from 'react'
import { useInventoryLimits } from '../limits'
import { Alert } from '../../../components/ui/Alert'
import { Button } from '../../../components/ui/Button'
import { Checkbox } from '../../../components/ui/Checkbox'
import { Dialog } from '../../../components/ui/Dialog'
import { PasswordField } from '../../../components/ui/PasswordField'
import { Spinner } from '../../../components/ui/Spinner'
import { TextField } from '../../../components/ui/TextField'
import { ApiError } from '../../../lib/api'
import { toFormErrors } from '../../../lib/formErrors'
import { hostsApi } from '../api/inventoryApi'
import { toHostDraft, toHostInput } from '../drafts'
import { credentialNeedsPassword, credentialProblem } from '../hostMenu'
import { scanPoolSizes } from '../scanConnections'
import { scanProposals, type ScanProposal } from '../scanProposals'
import { DEFAULT_CAPTURE_SECONDS, PROTOCOL_INFO, type Host, type InternalScanLogin, type ScanFindings, type ScannedGuest, type ServiceProtocol } from '../types'
import styles from './ScanDialog.module.css'

interface BulkScanDialogProps {
  /** The hosts to scan (ones the user can manage). */
  hosts: Host[]
  /** Administrators can add hosts for VMs that aren't in NKeeper yet. */
  canAddHosts: boolean
  onClose: () => void
  /** Each host the applied findings changed or added. */
  onApplied: (host: Host) => void
}

interface Item {
  host: Host
  login: InternalScanLogin | null
  sshPort: number | null
  status: 'waiting' | 'scanning' | 'done' | 'failed' | 'skipped'
  message?: string
  findings?: ScanFindings
}

type ScanProtocol = Extract<ServiceProtocol, 'Ssh' | 'Rpc' | 'Rdp'>

/** The ways an internal scan can log in, as the picker lists them. */
const SCAN_PROTOCOLS: { protocol: ScanProtocol; label: string }[] = [
  { protocol: 'Ssh', label: 'SSH (Linux and Unix)' },
  { protocol: 'Rpc', label: 'RPC (WMI, Windows)' },
  { protocol: 'Rdp', label: 'Remote Desktop (Windows: signs in, runs a read-only script, signs out; slow)' },
]

/** RDP signs in to a whole desktop session, so it is used only when chosen. */
const DEFAULT_PROTOCOLS: ReadonlySet<ScanProtocol> = new Set(['Ssh', 'Rpc'])

/** The chosen protocols as words: "SSH", "SSH or RPC", "SSH, RPC or RDP". */
const describe = (protocols: ReadonlySet<ScanProtocol>) => {
  const labels = SCAN_PROTOCOLS.filter((p) => protocols.has(p.protocol)).map((p) => PROTOCOL_INFO[p.protocol].label)
  return labels.length === 0 ? 'no protocol' : labels.length === 1 ? labels[0] : `${labels.slice(0, -1).join(', ')} or ${labels[labels.length - 1]}`
}

/** The services an internal scan can log in with, as in Tasks ▸ Scan ▸ Internal: the chosen protocols only, in the host's order, Remote Desktop last (it's the heaviest). */
const scannable = (host: Host, protocols: ReadonlySet<ScanProtocol>) =>
  host.services
    .map((service, index) => ({ service, index }))
    .filter(({ service }) => protocols.has(service.protocol as ScanProtocol))
    .sort((a, b) => Number(a.service.protocol === 'Rdp') - Number(b.service.protocol === 'Rdp'))

const sshPortOf = (host: Host, serviceIndex: number) => {
  const service = host.services[serviceIndex]
  return service.protocol === 'Ssh' ? (service.port ?? PROTOCOL_INFO.Ssh.defaultPort ?? 22) : null
}

/** The host's first service of the chosen protocols with a saved login that needs no typing, and that login. */
function savedLogin(host: Host, protocols: ReadonlySet<ScanProtocol>): { login: InternalScanLogin | null; sshPort: number | null; skip?: string } {
  const services = scannable(host, protocols)
  if (services.length === 0) {
    return { login: null, sshPort: null, skip: `No ${describe(protocols)} service` }
  }
  for (const { service, index } of services) {
    const credential = host.credentials.find((c) => credentialProblem(c, service.protocol) === null && !credentialNeedsPassword(c, service.protocol))
    if (credential) {
      return { login: { serviceIndex: index, credentialId: credential.id }, sshPort: sshPortOf(host, index) }
    }
  }
  return { login: null, sshPort: null, skip: `No saved ${describe(protocols)} login with a password (or SSH key)` }
}

/**
 * Internal scans of several hosts (from the bulk panel): each logs in over SSH, RPC (WMI, for
 * Windows) or, when chosen, Remote Desktop, with its own saved login, or one login for all, a few at a time. The findings are then reviewed together and only
 * the chosen ones are saved.
 */
export function BulkScanDialog({ hosts, canAddHosts, onClose, onApplied }: BulkScanDialogProps) {
  const [mode, setMode] = useState<'saved' | 'oneOff'>('saved')
  const [username, setUsername] = useState('')
  const [password, setPassword] = useState('')
  const [domain, setDomain] = useState('')
  const [trustNewKeys, setTrustNewKeys] = useState(false)
  const [captureSeconds, setCaptureSeconds] = useState(DEFAULT_CAPTURE_SECONDS)
  const [protocols, setProtocols] = useState<ReadonlySet<ScanProtocol>>(DEFAULT_PROTOCOLS)
  const [items, setItems] = useState<Item[] | null>(null)
  const [setupError, setSetupError] = useState<string | null>(null)
  /** Stops the running scans, on the server and the hosts too, when the dialog closes (Stop) or the page changes. */
  const running = useRef<AbortController | null>(null)
  const { bulkScanParallel, bulkRdpScanParallel } = useInventoryLimits()

  useEffect(() => () => running.current?.abort(), [])

  const readyCount = useMemo(
    () => hosts.filter((h) => (mode === 'saved' ? savedLogin(h, protocols).login : scannable(h, protocols).length > 0)).length,
    [hosts, mode, protocols],
  )
  /** How many of the hosts have a service of each protocol. */
  const withProtocol = (protocol: ScanProtocol) => hosts.filter((h) => h.services.some((s) => s.protocol === protocol)).length

  function toggleProtocol(protocol: ScanProtocol, on: boolean) {
    setProtocols((current) => {
      const next = new Set(current)
      if (on) {
        next.add(protocol)
      } else {
        next.delete(protocol)
      }
      return next
    })
  }

  async function start() {
    if (mode === 'oneOff' && !username.trim()) {
      setSetupError('Enter the username to log in with.')
      return
    }
    const initial: Item[] = hosts.map((host) => {
      const saved = savedLogin(host, protocols)
      if (mode === 'saved') {
        const login = saved.login ? withCapture(host, saved.login, captureSeconds) : null
        return { host, login, sshPort: saved.sshPort, status: login ? 'waiting' : 'skipped', message: saved.skip }
      }
      const [first] = scannable(host, protocols)
      if (!first) {
        return { host, login: null, sshPort: null, status: 'skipped', message: `No ${describe(protocols)} service` }
      }
      const rpcDomain = first.service.protocol !== 'Ssh' && domain.trim() ? { domain: domain.trim() } : {}
      return {
        host,
        login: withCapture(host, { serviceIndex: first.index, username: username.trim(), password, ...rpcDomain }, captureSeconds),
        sshPort: sshPortOf(host, first.index),
        status: 'waiting',
      }
    })
    setItems(initial)
    const controller = new AbortController()
    running.current = controller
    const { signal } = controller

    const update = (id: string, patch: Partial<Item>) =>
      !signal.aborted && setItems((current) => current?.map((item) => (item.host.id === id ? { ...item, ...patch } : item)) ?? current)
    // Remote Desktop scans have their own, smaller pool: each holds a desktop session in guacd.
    const waiting = initial.filter((item) => item.status === 'waiting')
    const isRdp = (item: Item) => item.host.services[item.login!.serviceIndex].protocol === 'Rdp'
    const [others, rdp] = [waiting.filter((item) => !isRdp(item)), waiting.filter(isRdp)]
    const sizes = scanPoolSizes({ waiting: others.length, atOnce: bulkScanParallel }, { waiting: rdp.length, atOnce: bulkRdpScanParallel })
    const scanOne = async (item: Item) => {
      update(item.host.id, { status: 'scanning' })
      try {
        let response = await hostsApi.scanInternal(item.host.id, item.login!, undefined, signal)
        if (response.status === 'trustRequired' && response.hostKey) {
          if (!trustNewKeys) {
            const what = item.host.services[item.login!.serviceIndex].protocol === 'Rdp' ? 'TLS certificate' : 'SSH host key'
            update(item.host.id, { status: 'skipped', message: `Its ${what} isn’t trusted yet: scan it on its own to check it, or trust new keys.` })
            return
          }
          response = await hostsApi.scanInternal(item.host.id, item.login!, response.hostKey.fingerprint, signal)
        }
        update(item.host.id, response.findings ? { status: 'done', findings: response.findings } : { status: 'failed', message: 'The scan returned nothing.' })
      } catch (error) {
        update(item.host.id, { status: 'failed', message: error instanceof ApiError ? error.message : 'The scan failed.' })
      }
    }
    const worker = async (queue: Item[]) => {
      for (let item = queue.shift(); item && !signal.aborted; item = queue.shift()) {
        await scanOne(item)
      }
    }
    await Promise.all([
      ...Array.from({ length: sizes.others }, () => worker(others)),
      ...Array.from({ length: sizes.rdp }, () => worker(rdp)),
    ])
  }

  const finished = items !== null && items.every((item) => item.status !== 'waiting' && item.status !== 'scanning')
  if (items && finished) {
    return <BulkScanReview items={items} canAddHosts={canAddHosts} onClose={onClose} onApplied={onApplied} />
  }

  const title = `Internal scan of ${hosts.length} hosts`
  if (items) {
    const done = items.filter((i) => i.status !== 'waiting' && i.status !== 'scanning').length
    return (
      <Dialog title={title} description={`${done} of ${items.length} finished…`} size="lg" onClose={onClose} footer={<Button variant="secondary" onClick={onClose}>Stop</Button>}>
        <ScanProgress items={items} />
      </Dialog>
    )
  }

  return (
    <Dialog
      title={title}
      description="Each host gets one login that reads its own settings. Nothing is saved until you review the results."
      onClose={onClose}
      footer={
        <>
          <Button variant="secondary" onClick={onClose}>
            Cancel
          </Button>
          <Button onClick={() => void start()} disabled={readyCount === 0}>
            {readyCount === 1 ? 'Scan 1 host' : `Scan ${readyCount} hosts`}
          </Button>
        </>
      }
    >
      <div className={styles.text}>
        {setupError ? <Alert>{setupError}</Alert> : null}
        <fieldset className={styles.group}>
          <legend className={styles.heading}>Scan over</legend>
          {SCAN_PROTOCOLS.map(({ protocol, label }) => (
            <Checkbox
              key={protocol}
              label={`${label} · ${withProtocol(protocol)} of ${hosts.length}`}
              checked={protocols.has(protocol)}
              onChange={(e) => toggleProtocol(protocol, e.target.checked)}
            />
          ))}
          <p className={styles.muted}>A host with several is scanned over its first SSH or RPC service, and over Remote Desktop only when it has neither.</p>
        </fieldset>
        <fieldset className={styles.group}>
          <legend className={styles.heading}>Dependency map</legend>
          <label className={styles.choice}>
            Watch new outgoing connections for
            <select value={captureSeconds} onChange={(e) => setCaptureSeconds(Number(e.target.value))} aria-label="Watch new outgoing connections for">
              {CAPTURE_CHOICES.map(({ seconds, label }) => (
                <option key={seconds} value={seconds}>
                  {label}
                </option>
              ))}
            </select>
          </label>
          <p className={styles.muted}>
            Linux hosts over SSH: their open connections are always recorded. Watching also catches short ones (tcpdump, as root: only each
            connection’s first packet, headers only). On a hypervisor it sees its VMs’ connections too. Longer watches find more.
          </p>
        </fieldset>
        <fieldset className={styles.group}>
          <legend className={styles.heading}>Log in with</legend>
          <label className={styles.choice}>
            <input type="radio" name="bulk-scan-login" checked={mode === 'saved'} onChange={() => setMode('saved')} />
            Each host’s saved login (hosts without one are skipped)
          </label>
          <label className={styles.choice}>
            <input type="radio" name="bulk-scan-login" checked={mode === 'oneOff'} onChange={() => setMode('oneOff')} />
            One login for all of them (used once, not saved)
          </label>
        </fieldset>
        {mode === 'oneOff' ? (
          <>
            <TextField label="Username" value={username} onChange={(e) => setUsername(e.target.value)} autoComplete="username" spellCheck={false} />
            <PasswordField label="Password" value={password} onChange={(e) => setPassword(e.target.value)} autoComplete="current-password" />
            <TextField
              label="Domain (RPC and RDP only, optional)"
              value={domain}
              onChange={(e) => setDomain(e.target.value)}
              autoComplete="off"
              spellCheck={false}
            />
          </>
        ) : null}
        <Checkbox
          label={protocols.has('Rdp') ? 'Trust new SSH host keys and RDP certificates (first connection)' : 'Trust new SSH host keys (first connection)'}
          checked={trustNewKeys}
          onChange={(e) => setTrustNewKeys(e.target.checked)}
        />
        <p className={styles.muted}>
          Without it, hosts NKeeper hasn’t connected to before are skipped, so you can check their keys one at a time. Changed keys and
          certificates are always refused.
        </p>
      </div>
    </Dialog>
  )
}

/** SSH scans (Linux) watch for new connections for the dependency map; the others can't. */
function withCapture(host: Host, login: InternalScanLogin, seconds: number): InternalScanLogin {
  return host.services[login.serviceIndex]?.protocol === 'Ssh' ? { ...login, connectionCaptureSeconds: seconds } : login
}

const CAPTURE_CHOICES = [
  { seconds: 0, label: 'don’t watch' },
  { seconds: DEFAULT_CAPTURE_SECONDS, label: `${DEFAULT_CAPTURE_SECONDS} seconds` },
  { seconds: 60, label: '1 minute' },
  { seconds: 120, label: '2 minutes' },
  { seconds: 300, label: '5 minutes' },
]

const STATUS: Record<Item['status'], string> = { waiting: 'Waiting', scanning: 'Scanning…', done: 'Done', failed: 'Failed', skipped: 'Skipped' }

function ScanProgress({ items }: { items: Item[] }) {
  return (
    <ul className={styles.progress}>
      {items.map((item) => (
        <li key={item.host.id}>
          {item.status === 'scanning' ? <Spinner size="sm" /> : null}
          <strong>{item.host.name}</strong> <span className={styles.muted}>{STATUS[item.status]}</span>
          {item.message ? <span className={styles.detail}> · {item.message}</span> : null}
        </li>
      ))}
    </ul>
  )
}

interface ReviewProps {
  items: Item[]
  canAddHosts: boolean
  onClose: () => void
  onApplied: (host: Host) => void
}

/** The first of each VM (by its identity): two nodes of a Proxmox cluster report the same guests. */
function uniqueGuests(guests: ScannedGuest[]): ScannedGuest[] {
  const seen = new Set<string>()
  return guests.filter((g) => !seen.has(g.virtualMachineId) && seen.add(g.virtualMachineId))
}

function BulkScanReview({ items, canAddHosts, onClose, onApplied }: ReviewProps) {
  const { scanUsersPreselectedUpTo } = useInventoryLimits()
  const scanned = useMemo(() => items.filter((i) => i.status === 'done' && i.findings), [items])
  const problems = useMemo(() => items.filter((i) => i.status === 'failed' || i.status === 'skipped'), [items])
  const perHost = useMemo(
    () => scanned.map((item) => ({ item, proposals: scanProposals(item.host, item.findings!, item.sshPort, scanUsersPreselectedUpTo) })).filter((h) => h.proposals.length > 0),
    [scanned, scanUsersPreselectedUpTo],
  )
  const guests = useMemo(() => scanned.flatMap((i) => i.findings!.guests), [scanned])
  const links = useMemo(() => uniqueGuests(guests.filter((g) => g.linkProposed && g.guestHostId && g.hypervisorHostId)), [guests])
  const addable = useMemo(
    () => (canAddHosts ? uniqueGuests(guests.filter((g) => g.newHost && g.hypervisorHostId)) : []),
    [guests, canAddHosts],
  )
  // Hosts linked to a scanned hypervisor that no scan found (one may have found it on another hypervisor).
  const missing = useMemo(() => {
    const found = new Set(guests.map((g) => g.guestHostId).filter(Boolean))
    const seen = new Set<string>()
    return scanned
      .flatMap((i) => i.findings!.missingGuests ?? [])
      .filter((m) => m.canManage && !found.has(m.hostId) && !seen.has(m.hostId) && seen.add(m.hostId))
  }, [scanned, guests])
  // Two scanned hypervisors can each have a VM matching one host (every site's "zproxy"): let the user pick.
  const contested = useMemo(() => {
    const claims = new Map<string, number>()
    links.forEach((g) => claims.set(g.guestHostId!, (claims.get(g.guestHostId!) ?? 0) + 1))
    return new Set([...claims].filter(([, count]) => count > 1).map(([id]) => id))
  }, [links])

  const [chosen, setChosen] = useState<ReadonlySet<string>>(
    () =>
      new Set([
        ...perHost.flatMap(({ item, proposals }) => proposals.filter((p) => p.checked).map((p) => `${item.host.id}:${p.key}`)),
        ...links.filter((g) => !contested.has(g.guestHostId!)).map((g) => `link:${g.virtualMachineId}`),
      ]),
  )
  const [saving, setSaving] = useState(false)
  const [errors, setErrors] = useState<string[]>([])

  function toggle(key: string, on: boolean) {
    setChosen((current) => {
      const next = new Set(current)
      if (on) {
        next.add(key)
      } else {
        next.delete(key)
      }
      return next
    })
  }

  /** A "Select all / none" button for a list of guests, keyed by prefix. */
  function selectAll(prefix: string, list: ScannedGuest[]) {
    const keys = list.map((g) => `${prefix}:${g.virtualMachineId}`)
    const all = keys.every((k) => chosen.has(k))
    return list.length > 1 ? (
      <div>
        <Button
          variant="ghost"
          size="sm"
          onClick={() =>
            setChosen((current) => {
              const next = new Set(current)
              keys.forEach((k) => (all ? next.delete(k) : next.add(k)))
              return next
            })
          }
        >
          {all ? 'Select none' : `Select all ${list.length}`}
        </Button>
      </div>
    ) : null
  }

  async function apply() {
    setSaving(true)
    const failures: string[] = []
    const message = (error: unknown) => {
      const e = toFormErrors(error)
      return [e.message, ...Object.values(e.fields)].filter(Boolean).join(' ') || 'it couldn’t be saved'
    }
    for (const { item, proposals } of perHost) {
      const picked: ScanProposal[] = proposals.filter((p) => chosen.has(`${item.host.id}:${p.key}`) && !p.needsName)
      if (picked.length === 0) {
        continue
      }
      const draft = toHostDraft(item.host)
      picked.forEach((p) => p.apply(draft))
      try {
        onApplied(await hostsApi.update(item.host.id, toHostInput(draft, item.host.version)))
      } catch (error) {
        failures.push(`${item.host.name}: ${message(error)}`)
      }
    }
    const pickedLinks = links.filter((g) => chosen.has(`link:${g.virtualMachineId}`))
    if (pickedLinks.length > 0) {
      try {
        const updated = await hostsApi.linkVirtualMachines(
          pickedLinks.map((g) => ({ guestId: g.guestHostId!, hypervisorId: g.hypervisorHostId!, virtualMachineId: g.virtualMachineId, cpuCores: g.cpuCores, memoryMiB: g.memoryMiB })),
        )
        updated.forEach(onApplied)
      } catch (error) {
        failures.push(`Virtual machine links: ${message(error)}`)
      }
    }
    const pickedNew = addable.filter((g) => chosen.has(`new:${g.virtualMachineId}`))
    if (pickedNew.length > 0) {
      try {
        const created = await hostsApi.createFromScan(
          pickedNew.map((g) => ({ ...g.newHost!, hypervisorId: g.hypervisorHostId!, virtualMachineId: g.virtualMachineId, cpuCores: g.cpuCores, memoryMiB: g.memoryMiB })),
        )
        created.forEach(onApplied)
      } catch (error) {
        failures.push(`New hosts: ${message(error)}`)
      }
    }
    const pickedUnlinks = missing.filter((m) => chosen.has(`unlink:${m.hostId}`))
    if (pickedUnlinks.length > 0) {
      try {
        const updated = await hostsApi.bulkUpdate({
          hostIds: pickedUnlinks.map((m) => m.hostId),
          addTags: [],
          setTags: [],
          removeTags: [],
          hypervisor: { hypervisorId: null },
        })
        updated.forEach(onApplied)
      } catch (error) {
        failures.push(`Unlinking: ${message(error)}`)
      }
    }
    setSaving(false)
    setErrors(failures)
    if (failures.length === 0) {
      onClose()
    }
  }

  const anything = perHost.length + links.length + addable.length + missing.length > 0
  return (
    <Dialog
      title={`Scanned ${scanned.length} of ${items.length} hosts`}
      description={anything ? 'Choose what to apply. Nothing is saved until you do.' : undefined}
      size="lg"
      onClose={onClose}
      footer={
        <>
          <Button variant="secondary" onClick={onClose} disabled={saving}>
            {anything ? 'Cancel' : 'Close'}
          </Button>
          {anything ? (
            <Button onClick={() => void apply()} loading={saving} disabled={chosen.size === 0}>
              {chosen.size === 1 ? 'Apply 1 change' : `Apply ${chosen.size} changes`}
            </Button>
          ) : null}
        </>
      }
    >
      <div className={styles.results}>
        {errors.length > 0 ? (
          <Alert>
            Some changes weren’t saved: {errors.join(' ')}
          </Alert>
        ) : null}
        {!anything && scanned.length > 0 ? <Alert variant="info">The scans found nothing that the hosts don’t already have.</Alert> : null}

        {problems.length > 0 ? (
          <section className={styles.group} aria-label="Not scanned">
            <h3 className={styles.heading}>Not scanned</h3>
            <ul className={styles.notes}>
              {problems.map((item) => (
                <li key={item.host.id}>
                  <strong>{item.host.name}</strong>: {item.message}
                </li>
              ))}
            </ul>
          </section>
        ) : null}

        {perHost.map(({ item, proposals }) => (
          <fieldset key={item.host.id} className={styles.group}>
            <legend className={styles.heading}>{item.host.name}</legend>
            {proposals.map((p) => (
              <div key={p.key} className={styles.proposal}>
                <Checkbox
                  label={p.label}
                  checked={chosen.has(`${item.host.id}:${p.key}`) && !p.needsName}
                  disabled={Boolean(p.needsName)}
                  onChange={(event) => toggle(`${item.host.id}:${p.key}`, event.target.checked)}
                />
                <span className={styles.detail}>{p.needsName ? `${p.detail} · needs its service name: scan this host on its own (internally finds it)` : p.detail}</span>
              </div>
            ))}
          </fieldset>
        ))}

        {links.length > 0 ? (
          <fieldset className={styles.group}>
            <legend className={styles.heading}>Virtual machines</legend>
            {selectAll('link', links)}
            {links.map((g) => (
              <div key={g.virtualMachineId} className={styles.proposal}>
                <Checkbox
                  label={`${g.guestHostName} runs on ${g.hypervisorHostName}`}
                  checked={chosen.has(`link:${g.virtualMachineId}`)}
                  onChange={(event) => toggle(`link:${g.virtualMachineId}`, event.target.checked)}
                />
                {contested.has(g.guestHostId!) ? (
                  <span className={styles.detail}>
                    VMs on more than one hypervisor match it, so none is ticked: pick the one it really is.
                  </span>
                ) : g.note ? (
                  <span className={styles.detail}>{g.note}</span>
                ) : null}
              </div>
            ))}
          </fieldset>
        ) : null}

        {addable.length > 0 ? (
          <fieldset className={styles.group}>
            <legend className={styles.heading}>Add to NKeeper</legend>
            {selectAll('new', addable)}
            {addable.map((g) => (
              <div key={g.virtualMachineId} className={styles.proposal}>
                <Checkbox
                  label={`Add ${g.newHost!.name}`}
                  checked={chosen.has(`new:${g.virtualMachineId}`)}
                  onChange={(event) => toggle(`new:${g.virtualMachineId}`, event.target.checked)}
                />
                <span className={styles.detail}>
                  on {g.hypervisorHostName} · {g.newHost!.ipAddress ?? `hostname ${g.newHost!.hostname}`}
                  {g.namesake ? ` · ${g.namesake}` : ''}
                </span>
              </div>
            ))}
          </fieldset>
        ) : null}

        {missing.length > 0 ? (
          <fieldset className={styles.group}>
            <legend className={styles.heading}>No longer here</legend>
            <p className={styles.muted}>
              NKeeper has these running on a scanned host, but no scan found them. Unlinking keeps each as a virtual machine, with no host it
              runs on.
            </p>
            {missing.length > 1 ? (
              <div>
                <Button
                  variant="ghost"
                  size="sm"
                  onClick={() =>
                    setChosen((current) => {
                      const keys = missing.map((m) => `unlink:${m.hostId}`)
                      const all = keys.every((k) => current.has(k))
                      const next = new Set(current)
                      keys.forEach((k) => (all ? next.delete(k) : next.add(k)))
                      return next
                    })
                  }
                >
                  {missing.every((m) => chosen.has(`unlink:${m.hostId}`)) ? 'Select none' : `Select all ${missing.length}`}
                </Button>
              </div>
            ) : null}
            {missing.map((m) => (
              <div key={m.hostId} className={styles.proposal}>
                <Checkbox
                  label={`Unlink ${m.name} from ${m.hypervisorHostName}`}
                  checked={chosen.has(`unlink:${m.hostId}`)}
                  onChange={(event) => toggle(`unlink:${m.hostId}`, event.target.checked)}
                />
              </div>
            ))}
          </fieldset>
        ) : null}
      </div>
    </Dialog>
  )
}
