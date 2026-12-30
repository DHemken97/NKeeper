import { useEffect, useMemo, useState } from 'react'
import { useInventoryLimits } from '../limits'
import { locationTagsOf } from '../locations'
import { Alert } from '../../../components/ui/Alert'
import { Button } from '../../../components/ui/Button'
import { Checkbox } from '../../../components/ui/Checkbox'
import { Dialog } from '../../../components/ui/Dialog'
import { Spinner } from '../../../components/ui/Spinner'
import { ApiError } from '../../../lib/api'
import { toFormErrors } from '../../../lib/formErrors'
import { hostsApi } from '../api/inventoryApi'
import { toHostDraft, toHostInput } from '../drafts'
import { CLUSTER_TAG, scanProposals, type ScanProposal } from '../scanProposals'
import { formatMemory, PROTOCOL_INFO, primaryAddress, type Host, type HostInput, type InternalScanLogin, type HostService, type HostTag, type ProposedHost, type ScanFindings, type ScannedGuest } from '../types'
import { DEFAULT_SSH_SCAN_CHOICES } from '../sshScanChoices'
import { SshScanOptions } from './SshScanOptions'
import styles from './ScanDialog.module.css'

interface ScanDialogProps {
  host: Host
  kind: 'internal' | 'external'
  /** Internal scans: how to log in. */
  login?: InternalScanLogin
  onClose: () => void
  /** Each host the chosen findings changed or added (the scanned host, VMs linked to it, new hosts). */
  onApplied: (host: Host) => void
  /** Administrators can add hosts for VMs that aren't in NKeeper yet. */
  canAddHosts: boolean
}

type Phase =
  | { kind: 'confirm' }
  | { kind: 'scanning' }
  | { kind: 'trust'; algorithm: string; fingerprint: string }
  | { kind: 'results'; findings: ScanFindings }
  | { kind: 'failed'; message: string }

/**
 * Tasks ▸ Scan: runs an internal (one SSH login) or external (network) scan, then lists what it
 * found as changes to pick from. Only the chosen changes are saved, as an ordinary host update.
 */
export function ScanDialog({ host, kind, login, onClose, onApplied, canAddHosts }: ScanDialogProps) {
  const scanService = login ? host.services[login.serviceIndex] : undefined
  const overSsh = kind === 'internal' && scanService?.protocol === 'Ssh'
  // An external scan is visible on the network, so it waits for a go-ahead; one over SSH has options to choose first.
  const [phase, setPhase] = useState<Phase>({ kind: kind === 'external' || overSsh ? 'confirm' : 'scanning' })
  const [choices, setChoices] = useState(DEFAULT_SSH_SCAN_CHOICES)
  const [trust, setTrust] = useState<string | undefined>(undefined)
  const [attempt, setAttempt] = useState(0)
  const running = phase.kind === 'scanning'

  useEffect(() => {
    if (!running) {
      return
    }
    // Closing the dialog stops the scan itself, not only the wait for it.
    const controller = new AbortController()
    const { signal } = controller
    const scan = kind === 'internal' ? hostsApi.scanInternal(host.id, overSsh ? { ...login!, ...choices } : login!, trust, signal) : hostsApi.scanExternal(host.id, signal)
    scan.then(
      (response) => {
        if (signal.aborted) {
          return
        }
        if (response.status === 'trustRequired' && response.hostKey) {
          setPhase({ kind: 'trust', ...response.hostKey })
        } else if (response.findings) {
          setPhase({ kind: 'results', findings: response.findings })
        }
      },
      (error: unknown) => {
        if (!signal.aborted) {
          setPhase({ kind: 'failed', message: error instanceof ApiError ? error.message : 'The scan failed.' })
        }
      },
    )
    return () => controller.abort()
    // `attempt` re-runs the scan (e.g. after trusting the host key).
  }, [running, attempt, kind, host.id, login, trust, overSsh, choices])

  function start() {
    setPhase({ kind: 'scanning' })
    setAttempt((n) => n + 1)
  }

  const title = kind === 'internal' ? `Internal scan of ${host.name}` : `External scan of ${host.name}`
  const sshPort = scanService?.protocol === 'Ssh' ? (scanService.port ?? PROTOCOL_INFO.Ssh.defaultPort ?? 22) : null
  const overRdp = scanService?.protocol === 'Rdp'

  if (phase.kind === 'results') {
    return (
      <ScanResults
        title={title}
        host={host}
        findings={phase.findings}
        sshPort={sshPort}
        canAddHosts={canAddHosts}
        onClose={onClose}
        onApplied={onApplied}
      />
    )
  }

  return (
    <Dialog
      title={title}
      description={
        kind === 'external'
          ? `From the NKeeper server to ${primaryAddress(host)}.`
          : overRdp
            ? 'Signs in over Remote Desktop, runs a read-only script from NKeeper’s drive, then signs out.'
            : 'One login that reads the host’s own settings.'
      }
      onClose={onClose}
      footer={
        <>
          <Button variant="secondary" onClick={onClose}>
            {phase.kind === 'failed' ? 'Close' : 'Cancel'}
          </Button>
          {phase.kind === 'confirm' ? <Button onClick={start}>Start scan</Button> : null}
          {phase.kind === 'trust' ? (
            <Button
              onClick={() => {
                setTrust(phase.fingerprint)
                start()
              }}
            >
              Trust and scan
            </Button>
          ) : null}
          {phase.kind === 'failed' ? <Button onClick={start}>Try again</Button> : null}
        </>
      }
    >
      {phase.kind === 'confirm' && overSsh ? (
        <div className={styles.text}>
          <SshScanOptions value={choices} onChange={setChoices} />
        </div>
      ) : null}
      {phase.kind === 'confirm' && kind === 'external' ? (
        <p className={styles.text}>
          NKeeper will try common ports (SSH, RDP, VNC, web, file sharing, databases…) on this host and read what it can: open ports, the SSH
          banner, reverse DNS, and the MAC address if the host is on the server’s network segment. Network monitoring will see this as a
          port scan. To avoid that, use an internal scan, which is a single SSH login.
        </p>
      ) : null}
      {phase.kind === 'scanning' ? (
        <div className={styles.status}>
          <Spinner />
          <span>
            {kind === 'external'
              ? 'Probing ports…'
              : overRdp
                ? 'Signing in over Remote Desktop and running the collection script. This takes a minute or two…'
                : overSsh && choices.connectionCaptureSeconds > 0
                  ? `Logging in and reading the host’s settings, then (on Linux) watching its new connections for ${choices.connectionCaptureSeconds} seconds…`
                  : 'Logging in and reading the host’s settings…'}
          </span>
        </div>
      ) : null}
      {phase.kind === 'trust' ? (
        <div className={styles.text}>
          {overRdp ? (
            <>
              <p>This is the first Remote Desktop connection to {host.name}. Check its certificate before NKeeper signs in:</p>
              <p className={styles.fingerprint}>SHA-256 {phase.fingerprint}</p>
              <p className={styles.muted}>The certificate is then trusted for Remote Desktop sessions too.</p>
            </>
          ) : (
            <>
              <p>This is the first SSH connection to {host.name}. Check its host key before NKeeper logs in:</p>
              <p className={styles.fingerprint}>
                {phase.algorithm} SHA256:{phase.fingerprint}
              </p>
              <p className={styles.muted}>The key is then trusted for SSH sessions too.</p>
            </>
          )}
        </div>
      ) : null}
      {phase.kind === 'failed' ? <Alert>{phase.message}</Alert> : null}
    </Dialog>
  )
}

interface ScanResultsProps {
  title: string
  host: Host
  findings: ScanFindings
  sshPort: number | null
  canAddHosts: boolean
  onClose: () => void
  onApplied: (host: Host) => void
}

const GROUPS: { group: ScanProposal['group']; title: string }[] = [
  { group: 'Host', title: 'Host details' },
  { group: 'Network', title: 'Network interfaces' },
  { group: 'Services', title: 'Services' },
  { group: 'Logins', title: 'Logins' },
]

function ScanResults({ title, host, findings, sshPort, canAddHosts, onClose, onApplied }: ScanResultsProps) {
  const { scanUsersPreselectedUpTo, locationTags } = useInventoryLimits()
  // Machines found on this host's network are where it is.
  const here = locationTagsOf(host, locationTags)
  const proposals = useMemo(() => scanProposals(host, findings, sshPort, scanUsersPreselectedUpTo), [host, findings, sshPort, scanUsersPreselectedUpTo])
  const [chosen, setChosen] = useState<ReadonlySet<string>>(() => new Set(proposals.filter((p) => p.checked).map((p) => p.key)))
  // Names typed for proposals that need one (an Oracle service seen from outside).
  const [names, setNames] = useState<Record<string, string>>({})
  const links = useMemo(() => findings.guests.filter((g) => g.linkProposed && g.guestHostId && g.hypervisorHostId), [findings])
  const [chosenLinks, setChosenLinks] = useState<ReadonlySet<string>>(() => new Set(links.map((g) => g.virtualMachineId)))
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const otherPorts = findings.ports.filter((p) => p.protocol === null)
  // Guests NKeeper doesn't have can be added, unticked: adding hosts is a bigger step than linking.
  const addable = canAddHosts ? findings.guests.filter((g) => g.newHost && g.hypervisorHostId) : []
  const [chosenNew, setChosenNew] = useState<ReadonlySet<string>>(new Set())
  const unlinked = findings.guests.filter((g) => !links.includes(g) && !addable.includes(g))
  // The cluster's other nodes: the ones NKeeper lacks can be added (administrators only), the ones it has tagged.
  const clusterNodes = findings.clusterNodes ?? []
  const cluster = findings.proxmoxCluster ?? null
  const addableNodes = canAddHosts ? clusterNodes.filter((n) => n.newHost) : []
  const taggableNodes = cluster ? clusterNodes.filter((n) => n.tagProposed && n.hostId) : []
  const [chosenNodes, setChosenNodes] = useState<ReadonlySet<string>>(() => new Set([...addableNodes, ...taggableNodes].map((n) => n.name)))
  const otherNodes = clusterNodes.filter((n) => !addableNodes.includes(n) && !taggableNodes.includes(n) && n.note)
  const nodeAddresses = new Set(addableNodes.map((n) => n.newHost!.ipAddress).filter(Boolean))
  const neighbors = findings.neighbors ?? []
  // Neighbours NKeeper doesn't have can be added (administrators only), unticked by default; cluster nodes are added as such.
  const addableNeighbors = canAddHosts ? neighbors.filter((n) => n.newHost && !nodeAddresses.has(n.ipAddress)) : []
  const knownNeighbors = neighbors.filter((n) => n.hostId)
  const unclearNeighbors = neighbors.filter((n) => !n.hostId && !n.newHost && n.note)
  const [chosenNeighbors, setChosenNeighbors] = useState<ReadonlySet<string>>(new Set())
  // Hosts linked here that the scan didn't find can be unlinked, unticked: the VM may only be hidden from this login.
  const missing = findings.missingGuests ?? []
  const unlinkable = missing.filter((m) => m.canManage)
  const [chosenUnlinks, setChosenUnlinks] = useState<ReadonlySet<string>>(new Set())
  const changeCount = chosen.size + chosenLinks.size + chosenNew.size + chosenNeighbors.size + chosenUnlinks.size + chosenNodes.size
  const anything =
    proposals.length + links.length + addable.length + addableNeighbors.length + unlinkable.length + addableNodes.length + taggableNodes.length > 0

  function toggleLink(id: string, on: boolean) {
    setChosenLinks((current) => {
      const next = new Set(current)
      if (on) {
        next.add(id)
      } else {
        next.delete(id)
      }
      return next
    })
  }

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

  async function apply() {
    const draft = toHostDraft(host)
    proposals.filter((p) => chosen.has(p.key) && (!p.needsName || names[p.key]?.trim())).forEach((p) => p.apply(draft, names[p.key]))
    setSaving(true)
    setError(null)
    try {
      if (chosen.size > 0) {
        onApplied(await hostsApi.update(host.id, toHostInput(draft, host.version)))
      }
      const chosenGuests = links.filter((g) => chosenLinks.has(g.virtualMachineId))
      if (chosenGuests.length > 0) {
        const updated = await hostsApi.linkVirtualMachines(
          chosenGuests.map((g) => ({ guestId: g.guestHostId!, hypervisorId: g.hypervisorHostId!, virtualMachineId: g.virtualMachineId, cpuCores: g.cpuCores, memoryMiB: g.memoryMiB, ...(g.interfaces?.length ? { interfaces: g.interfaces } : {}) })),
        )
        updated.forEach(onApplied)
      }
      const newGuests = addable.filter((g) => chosenNew.has(g.virtualMachineId))
      if (newGuests.length > 0) {
        const created = await hostsApi.createFromScan(
          newGuests.map((g) => ({ ...g.newHost!, hypervisorId: g.hypervisorHostId!, virtualMachineId: g.virtualMachineId, cpuCores: g.cpuCores, memoryMiB: g.memoryMiB, ...(g.interfaces?.length ? { interfaces: g.interfaces } : {}) })),
        )
        created.forEach(onApplied)
      }
      // New nodes get the scanned node's services (not its logins) and the cluster's tag.
      for (const node of addableNodes.filter((n) => chosenNodes.has(n.name))) {
        onApplied(await hostsApi.create(clusterNodeToInput(node.newHost!, host.services, cluster, here)))
      }
      const tagged = taggableNodes.filter((n) => chosenNodes.has(n.name))
      if (cluster && tagged.length > 0) {
        const updated = await hostsApi.bulkUpdate({
          hostIds: tagged.map((n) => n.hostId!),
          addTags: [],
          setTags: [{ name: CLUSTER_TAG, value: cluster }],
          removeTags: [],
        })
        updated.forEach(onApplied)
      }
      // Unlinked hosts stay virtual machines, just with no host they run on.
      const unlinks = unlinkable.filter((m) => chosenUnlinks.has(m.hostId))
      if (unlinks.length > 0) {
        const updated = await hostsApi.bulkUpdate({ hostIds: unlinks.map((m) => m.hostId), addTags: [], setTags: [], removeTags: [], hypervisor: { hypervisorId: null } })
        updated.forEach(onApplied)
      }
      // Neighbours become plain hosts (no hypervisor), one create each.
      for (const neighbor of addableNeighbors.filter((n) => chosenNeighbors.has(n.ipAddress))) {
        onApplied(await hostsApi.create(neighborToInput(neighbor.newHost!, here)))
      }
      onClose()
    } catch (failure) {
      const errors = toFormErrors(failure)
      setError([errors.message, ...Object.values(errors.fields)].filter(Boolean).join(' ') || 'The changes couldn’t be saved.')
    } finally {
      setSaving(false)
    }
  }

  return (
    <Dialog
      title={title}
      description={anything ? 'Choose what to apply. Nothing is saved until you do.' : undefined}
      size="lg"
      onClose={onClose}
      footer={
        <>
          <Button variant="secondary" onClick={onClose} disabled={saving}>
            {anything ? 'Cancel' : 'Close'}
          </Button>
          {anything ? (
            <Button onClick={() => void apply()} loading={saving} disabled={changeCount === 0}>
              {changeCount === 1 ? 'Apply 1 change' : `Apply ${changeCount} changes`}
            </Button>
          ) : null}
        </>
      }
    >
      <div className={styles.results}>
        {error ? <Alert>{error}</Alert> : null}
        {!anything ? <Alert variant="info">The scan found nothing that the host doesn’t already have.</Alert> : null}

        {GROUPS.map(({ group, title: heading }) => {
          const items = proposals.filter((p) => p.group === group)
          return items.length === 0 ? null : (
            <fieldset key={group} className={styles.group}>
              <legend className={styles.heading}>{heading}</legend>
              {items.map((p) => (
                <div key={p.key} className={styles.proposal}>
                  <Checkbox
                    label={p.label}
                    checked={chosen.has(p.key)}
                    disabled={Boolean(p.needsName && !names[p.key]?.trim())}
                    onChange={(event) => toggle(p.key, event.target.checked)}
                  />
                  <span className={styles.detail}>{p.detail}</span>
                  {p.needsName ? (
                    <input
                      className={styles.nameInput}
                      value={names[p.key] ?? ''}
                      onChange={(event) => {
                        const value = event.target.value
                        setNames((current) => ({ ...current, [p.key]: value }))
                        // Naming it is choosing it; clearing the name unchooses it.
                        toggle(p.key, value.trim().length > 0)
                      }}
                      placeholder={p.needsName.placeholder}
                      aria-label={`${p.needsName.label} for ${p.label} (${p.detail})`}
                      maxLength={128}
                      spellCheck={false}
                    />
                  ) : null}
                </div>
              ))}
            </fieldset>
          )
        })}

        {links.length > 0 ? (
          <fieldset className={styles.group}>
            <legend className={styles.heading}>Virtual machines</legend>
            {links.length > 1 ? (
              <div>
                <Button
                  variant="ghost"
                  size="sm"
                  onClick={() => setChosenLinks(chosenLinks.size === links.length ? new Set() : new Set(links.map((g) => g.virtualMachineId)))}
                >
                  {chosenLinks.size === links.length ? 'Select none' : `Select all ${links.length}`}
                </Button>
              </div>
            ) : null}
            {links.map((guest) => (
              <div key={guest.virtualMachineId} className={styles.proposal}>
                <Checkbox
                  label={`${guest.guestHostName} runs on ${guest.hypervisorHostName}`}
                  checked={chosenLinks.has(guest.virtualMachineId)}
                  onChange={(event) => toggleLink(guest.virtualMachineId, event.target.checked)}
                />
                <span className={styles.detail}>{guestDetail(guest)}</span>
              </div>
            ))}
          </fieldset>
        ) : null}

        {addable.length > 0 ? (
          <fieldset className={styles.group}>
            <legend className={styles.heading}>Add to NKeeper</legend>
            <p className={styles.muted}>
              Not in NKeeper yet. Each becomes a host linked to {addable[0].hypervisorHostName}
              {addable.some((g) => g.hypervisorHostId !== addable[0].hypervisorHostId) ? ' (or its node)' : ''}, with the address and MAC
              address the scan found. Add services and logins afterwards.
            </p>
            {addable.length > 1 ? (
              <div>
                <Button
                  variant="ghost"
                  size="sm"
                  onClick={() =>
                    setChosenNew(chosenNew.size === addable.length ? new Set() : new Set(addable.map((g) => g.virtualMachineId)))
                  }
                >
                  {chosenNew.size === addable.length ? 'Select none' : `Select all ${addable.length}`}
                </Button>
              </div>
            ) : null}
            {addable.map((guest) => (
              <div key={guest.virtualMachineId} className={styles.proposal}>
                <Checkbox
                  label={`Add ${guest.newHost!.name}`}
                  checked={chosenNew.has(guest.virtualMachineId)}
                  onChange={(event) =>
                    setChosenNew((current) => {
                      const next = new Set(current)
                      if (event.target.checked) {
                        next.add(guest.virtualMachineId)
                      } else {
                        next.delete(guest.virtualMachineId)
                      }
                      return next
                    })
                  }
                />
                <span className={styles.detail}>{newHostDetail(guest)}</span>
              </div>
            ))}
          </fieldset>
        ) : null}

        {addableNodes.length + taggableNodes.length + otherNodes.length > 0 ? (
          <fieldset className={styles.group}>
            <legend className={styles.heading}>{cluster ? `Proxmox cluster “${cluster}”` : 'Proxmox cluster'}</legend>
            {addableNodes.length > 0 ? (
              <p className={styles.muted}>
                Nodes NKeeper doesn’t have yet become hosts with {host.name}’s services{cluster ? ` and the tag ${CLUSTER_TAG}: ${cluster}` : ''}.
                Add their logins afterwards.
              </p>
            ) : null}
            {[...addableNodes, ...taggableNodes].map((node) => (
              <div key={node.name} className={styles.proposal}>
                <Checkbox
                  label={node.newHost ? `Add ${node.name}` : `Tag ${node.hostName} ${CLUSTER_TAG}: ${cluster}`}
                  checked={chosenNodes.has(node.name)}
                  onChange={(event) =>
                    setChosenNodes((current) => {
                      const next = new Set(current)
                      if (event.target.checked) {
                        next.add(node.name)
                      } else {
                        next.delete(node.name)
                      }
                      return next
                    })
                  }
                />
                <span className={styles.detail}>
                  {node.newHost
                    ? [node.newHost.ipAddress ?? node.newHost.hostname, node.newHost.macAddress, node.note].filter(Boolean).join(' · ')
                    : `node ${node.name}, matched by ${CLUSTER_MATCHED_BY[node.matchedBy!]}`}
                </span>
              </div>
            ))}
            {otherNodes.length > 0 ? (
              <ul className={styles.notes}>
                {otherNodes.map((node) => (
                  <li key={node.name}>
                    <strong>{node.name}</strong>: {node.note}
                  </li>
                ))}
              </ul>
            ) : null}
          </fieldset>
        ) : null}

        {unlinkable.length > 0 ? (
          <fieldset className={styles.group}>
            <legend className={styles.heading}>No longer here</legend>
            <p className={styles.muted}>
              NKeeper has these running here, but the scan didn’t find them: the VM was deleted or moved. Unlinking keeps the host as a
              virtual machine, with no host it runs on.
            </p>
            {unlinkable.length > 1 ? (
              <div>
                <Button
                  variant="ghost"
                  size="sm"
                  onClick={() => setChosenUnlinks(chosenUnlinks.size === unlinkable.length ? new Set() : new Set(unlinkable.map((m) => m.hostId)))}
                >
                  {chosenUnlinks.size === unlinkable.length ? 'Select none' : `Select all ${unlinkable.length}`}
                </Button>
              </div>
            ) : null}
            {unlinkable.map((m) => (
              <div key={m.hostId} className={styles.proposal}>
                <Checkbox
                  label={`Unlink ${m.name} from ${m.hypervisorHostName}`}
                  checked={chosenUnlinks.has(m.hostId)}
                  onChange={(event) =>
                    setChosenUnlinks((current) => {
                      const next = new Set(current)
                      if (event.target.checked) {
                        next.add(m.hostId)
                      } else {
                        next.delete(m.hostId)
                      }
                      return next
                    })
                  }
                />
              </div>
            ))}
          </fieldset>
        ) : null}

        {addableNeighbors.length > 0 ? (
          <fieldset className={styles.group}>
            <legend className={styles.heading}>Neighbours on the network</legend>
            <p className={styles.muted}>
              Seen in this host’s neighbour (ARP) table — machines it has talked to. Each becomes a plain host with the IP and MAC address
              found{here.length > 0 ? ` and the location of ${host.name} (${here.map((t) => `${t.name}: ${t.value}`).join(', ')})` : ''}; add services and
              logins afterwards.
            </p>
            {addableNeighbors.length > 1 ? (
              <div>
                <Button
                  variant="ghost"
                  size="sm"
                  onClick={() =>
                    setChosenNeighbors(chosenNeighbors.size === addableNeighbors.length ? new Set() : new Set(addableNeighbors.map((n) => n.ipAddress)))
                  }
                >
                  {chosenNeighbors.size === addableNeighbors.length ? 'Select none' : `Select all ${addableNeighbors.length}`}
                </Button>
              </div>
            ) : null}
            {addableNeighbors.map((neighbor) => (
              <div key={neighbor.ipAddress} className={styles.proposal}>
                <Checkbox
                  label={`Add ${neighbor.ipAddress}`}
                  checked={chosenNeighbors.has(neighbor.ipAddress)}
                  onChange={(event) =>
                    setChosenNeighbors((current) => {
                      const next = new Set(current)
                      if (event.target.checked) {
                        next.add(neighbor.ipAddress)
                      } else {
                        next.delete(neighbor.ipAddress)
                      }
                      return next
                    })
                  }
                />
                <span className={styles.detail}>{neighbor.macAddress ?? 'unknown MAC'}</span>
              </div>
            ))}
          </fieldset>
        ) : null}

        {knownNeighbors.length > 0 ? (
          <section className={styles.group} aria-label="Known neighbours">
            <h3 className={styles.heading}>Known neighbours</h3>
            <p className={styles.muted}>
              {knownNeighbors.length === 1 ? '1 neighbour is' : `${knownNeighbors.length} neighbours are`} already in NKeeper:{' '}
              {knownNeighbors.map((n) => `${n.hostName} (${n.ipAddress})`).join(', ')}.
            </p>
          </section>
        ) : null}

        {unclearNeighbors.length > 0 ? (
          <section className={styles.group} aria-label="Unclear neighbours">
            <h3 className={styles.heading}>Unclear neighbours</h3>
            <ul className={styles.notes}>
              {unclearNeighbors.map((n) => (
                <li key={n.ipAddress}>
                  <strong>{n.ipAddress}</strong>: {n.note}
                </li>
              ))}
            </ul>
          </section>
        ) : null}

        {unlinked.length + missing.length > unlinkable.length ? (
          <section className={styles.group} aria-label="Other virtual machines">
            <h3 className={styles.heading}>{links.length + addable.length > 0 ? 'Other virtual machines' : 'Virtual machines'}</h3>
            <ul className={styles.notes}>
              {unlinked.map((guest) => (
                <li key={guest.virtualMachineId}>
                  <strong>{guest.name}</strong>
                  {guest.node ? ` (on ${guest.node})` : ''}: {guest.note}
                </li>
              ))}
              {missing
                .filter((m) => !m.canManage)
                .map((m) => (
                  <li key={m.hostId}>
                    <strong>{m.name}</strong>: linked to {m.hypervisorHostName} but not found there; you can’t change it.
                  </li>
                ))}
            </ul>
          </section>
        ) : null}

        {otherPorts.length > 0 ? (
          <section className={styles.group} aria-label="Other open ports">
            <h3 className={styles.heading}>Other open ports</h3>
            <p className={styles.muted}>{otherPorts.map((p) => (p.name ? `${p.port} (${p.name})` : String(p.port))).join(', ')}</p>
          </section>
        ) : null}

        <ConnectionsSummary findings={findings} />

        {findings.notes.length > 0 ? (
          <section className={styles.group} aria-label="Scan notes">
            <h3 className={styles.heading}>Notes</h3>
            <ul className={styles.notes}>
              {findings.notes.map((note, index) => (
                <li key={index}>{note}</li>
              ))}
            </ul>
          </section>
        ) : null}
      </div>
    </Dialog>
  )
}

/** What the scan recorded for the dependency map: the outgoing connections it found, and on which hosts. */
function ConnectionsSummary({ findings }: { findings: ScanFindings }) {
  const connections = findings.connections ?? []
  const outside = findings.connectionsOutsideNetworks ?? 0
  if (connections.length === 0 && outside === 0) {
    return null
  }
  const own = connections.filter((c) => c.virtualMachineId === null && c.hostId).length
  const fromGuests = connections.filter((c) => c.virtualMachineId !== null && c.hostId)
  const guestHosts = new Set(fromGuests.map((c) => c.hostId)).size
  const unrecorded = connections.filter((c) => !c.hostId)
  const unrecordedGuests = new Set(unrecorded.map((c) => c.virtualMachineId)).size
  const plural = (n: number, one: string, many: string) => `${n} ${n === 1 ? one : many}`
  return (
    <section className={styles.group} aria-label="Outgoing connections">
      <h3 className={styles.heading}>Outgoing connections</h3>
      <p className={styles.muted}>
        Recorded for the dependency map (Reports ▸ Dependency map): {plural(own, 'connection', 'connections')} from this host
        {fromGuests.length > 0 ? `, and ${plural(fromGuests.length, 'connection', 'connections')} from ${plural(guestHosts, 'of its VMs', 'of its VMs')}` : ''}.
        {unrecorded.length > 0
          ? ` ${plural(unrecorded.length, 'connection', 'connections')} from ${plural(unrecordedGuests, 'guest', 'guests')} NKeeper doesn’t have (or you can’t change) weren’t recorded.`
          : ''}
        {outside > 0
          ? ` ${plural(outside, 'connection', 'connections')} to addresses outside the networks set in Settings ▸ Limits ${outside === 1 ? 'wasn’t' : 'weren’t'} recorded.`
          : ''}
      </p>
    </section>
  )
}

/** A plain host (no hypervisor) built from a neighbour NKeeper doesn't have yet. */
function neighborToInput(proposed: ProposedHost, tags: HostTag[]): HostInput {
  return {
    name: proposed.name,
    hostname: proposed.hostname,
    ipAddress: proposed.ipAddress,
    macAddress: proposed.macAddress,
    description: proposed.description,
    isVirtualMachine: false,
    hypervisorId: null,
    cpuCores: null,
    memoryMiB: null,
    serialNumber: null,
    jumpHostId: null,
    jumpCredentialId: null,
    zabbixHostId: null,
    tags,
    services: [],
    credentials: [],
  }
}

/** A Proxmox node NKeeper doesn't have yet: the scanned node's services (not iDRACs, each machine's own) and the cluster's tag. */
function clusterNodeToInput(proposed: ProposedHost, services: HostService[], cluster: string | null, tags: HostTag[]): HostInput {
  return {
    ...neighborToInput(proposed, tags),
    tags: [...tags.filter((t) => !cluster || t.name.toLowerCase() !== CLUSTER_TAG), ...(cluster ? [{ name: CLUSTER_TAG, value: cluster }] : [])],
    services: services.filter((s) => !s.address),
  }
}

const CLUSTER_MATCHED_BY = { mac: 'its MAC address', ip: 'its IP address', hostname: 'its hostname', name: 'its name' } as const

const PLATFORMS: Record<ScannedGuest['platform'], string> = { libvirt: 'libvirt VM', 'proxmox-qemu': 'Proxmox VM', 'proxmox-lxc': 'Proxmox container' }
const MATCHED_BY = { id: 'its VM identity', mac: 'its MAC address', name: 'its name' } as const

function guestDetail(guest: ScannedGuest): string {
  return [
    `${PLATFORMS[guest.platform]} “${guest.name}”${guest.state ? ` (${guest.state})` : ''}`,
    guest.matchedBy ? `matched by ${MATCHED_BY[guest.matchedBy]}` : null,
    guestResources(guest),
    guest.note,
  ]
    .filter(Boolean)
    .join(' · ')
}

/** What the hypervisor gives a guest, e.g. "4 vCPUs, 8 GiB"; null when unknown. */
function guestResources(guest: ScannedGuest): string | null {
  const parts = [
    guest.cpuCores ? `${guest.cpuCores} vCPU${guest.cpuCores === 1 ? '' : 's'}` : null,
    guest.memoryMiB ? formatMemory(guest.memoryMiB) : null,
    guestVlans(guest),
  ].filter(Boolean)
  return parts.length > 0 ? parts.join(', ') : null
}

/** The VLANs the hypervisor puts a guest's network cards on, e.g. "VLAN 20, 30". */
function guestVlans(guest: ScannedGuest): string | null {
  const vlans = [...new Set((guest.interfaces ?? []).map((i) => i.vlanId).filter((v) => v !== null))]
  return vlans.length > 0 ? `VLAN ${vlans.join(', ')}` : null
}

/** What a new host would get: its address, MAC address, and where it runs; and why a host with its name isn't it. */
function newHostDetail(guest: ScannedGuest): string {
  const host = guest.newHost!
  return [
    `${PLATFORMS[guest.platform]} on ${guest.hypervisorHostName}`,
    host.ipAddress ?? `hostname ${host.hostname}`,
    host.macAddress,
    guestResources(guest),
    guest.namesake,
  ]
    .filter(Boolean)
    .join(' · ')
}
