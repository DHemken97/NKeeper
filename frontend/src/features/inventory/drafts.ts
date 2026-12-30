import { isSupportedProtocol, SERVICE_TOOLS, type Host, type HostCredential, type HostInput, type HostInterface, type RdpSecurity, type ServiceProtocol } from './types'

/** Editor state for a host. Each list item has a `key` so React can track rows while editing. */

export interface ServiceDraft {
  key: number
  protocol: ServiceProtocol
  /** Kept as text so the field can be empty while typing. */
  port: string
  label: string
  /** Only used for RDP services. */
  rdpSecurity: RdpSecurity
  /** Only used for iDRAC services: the iDRAC's own address. */
  address: string
  /** SQL Server: the named instance, empty for the default one. Oracle: the service name (or SID). */
  instance: string
  /** Which of the service's tools the menus offer; null for all of them. */
  tools: string[] | null
}

export interface TagDraft {
  key: number
  name: string
  value: string
  /** Whether VMs running on the host inherit it. */
  inheritable: boolean
}

export interface AddressDraft {
  key: number
  /** With or without its prefix length: "10.0.0.5" or "10.0.0.5/24". */
  address: string
  natAddress: string
}

export interface InterfaceDraft {
  key: number
  name: string
  macAddress: string
  networkName: string
  /** Kept as text so the field can be empty while typing. */
  vlanId: string
  addresses: AddressDraft[]
  /** Found by scans; not typed in. */
  gatewayMac: string | null
}

export interface CredentialDraft {
  key: number
  /** Set for credentials that already exist on the server. */
  id?: string
  /** For a cloned host: the original credential whose stored secrets the server copies. */
  copyFrom?: string
  label: string
  username: string
  domain: string
  notes: string
  /** A new password to store; empty keeps the current one. */
  password: string
  clearPassword: boolean
  privateKey: string
  clearPrivateKey: boolean
  /** A new sudo password to store; empty keeps the current one. */
  sudoPassword: string
  clearSudoPassword: boolean
  /** Whether the server already holds a secret (it is never sent to the browser). */
  hasPassword: boolean
  hasPrivateKey: boolean
  hasSudoPassword: boolean
  /** The services (their draft keys) it's used with; null for all of them. */
  serviceKeys: number[] | null
}

export interface HostDraft {
  name: string
  hostname: string
  ipAddress: string
  macAddress: string
  description: string
  isVirtualMachine: boolean
  /** The host a VM runs on; empty for none. */
  hypervisorId: string
  /** Kept as text so the fields can be empty while typing. */
  cpuCores: string
  /** In GiB; decimals allowed. */
  memoryGiB: string
  serialNumber: string
  /** The jump host, or empty to connect directly. */
  jumpHostId: string
  /** The jump host's credential, or empty for its first usable one. */
  jumpCredentialId: string
  /** The Zabbix host it's linked to, or empty. */
  zabbixHostId: string
  interfaces: InterfaceDraft[]
  tags: TagDraft[]
  services: ServiceDraft[]
  credentials: CredentialDraft[]
}

let nextKey = 1
const key = () => nextKey++

export function newServiceDraft(
  protocol: ServiceProtocol = 'Ssh',
  port: number | null = null,
  label: string | null = null,
  rdpSecurity: RdpSecurity | null = null,
  address: string | null = null,
  instance: string | null = null,
  tools: string[] | null = null,
): ServiceDraft {
  return {
    key: key(),
    protocol,
    port: port === null ? '' : String(port),
    label: label ?? '',
    rdpSecurity: rdpSecurity ?? 'Auto',
    address: address ?? '',
    instance: instance ?? '',
    tools,
  }
}

/** A service's tools as the API takes them: only when some are off, and only for services with tools. */
export function serviceToolsInput(service: Pick<ServiceDraft, 'protocol' | 'tools'>) {
  return SERVICE_TOOLS[service.protocol] && service.tools !== null ? { tools: service.tools } : {}
}

export function newTagDraft(name = '', value: string | null = '', inheritable = true): TagDraft {
  return { key: key(), name, value: value ?? '', inheritable }
}

export function newAddressDraft(address = '', natAddress: string | null = ''): AddressDraft {
  return { key: key(), address, natAddress: natAddress ?? '' }
}

/** A new interface has an empty address row, ready to type in. */
export function newInterfaceDraft(existing?: HostInterface): InterfaceDraft {
  return {
    key: key(),
    name: existing?.name ?? '',
    macAddress: existing?.macAddress ?? '',
    networkName: existing?.networkName ?? '',
    vlanId: existing?.vlanId ? String(existing.vlanId) : '',
    addresses: existing ? existing.addresses.map((a) => newAddressDraft(a.address, a.natAddress)) : [newAddressDraft()],
    gatewayMac: existing?.gatewayMac ?? null,
  }
}

export function newCredentialDraft(existing?: HostCredential, serviceKeys: number[] | null = null): CredentialDraft {
  return {
    key: key(),
    id: existing?.id,
    label: existing?.label ?? '',
    username: existing?.username ?? '',
    domain: existing?.domain ?? '',
    notes: existing?.notes ?? '',
    password: '',
    clearPassword: false,
    privateKey: '',
    clearPrivateKey: false,
    sudoPassword: '',
    clearSudoPassword: false,
    hasPassword: existing?.hasPassword ?? false,
    hasPrivateKey: existing?.hasPrivateKey ?? false,
    hasSudoPassword: existing?.hasSudoPassword ?? false,
    serviceKeys,
  }
}

export function toHostDraft(host: Host | null): HostDraft {
  // Services of types NKeeper can't connect with can't be saved; the editor says they'll go.
  const services = host?.services.filter((s) => isSupportedProtocol(s.protocol)).map((s) => ({ id: s.id, draft: newServiceDraft(s.protocol, s.port, s.label, s.rdpSecurity, s.address, s.instance, s.tools ?? null) })) ?? []
  // A credential's services, by their drafts (services that are gone are dropped).
  const keysOf = (credential: HostCredential) =>
    credential.serviceIds == null ? null : services.filter((s) => s.id && credential.serviceIds!.includes(s.id)).map((s) => s.draft.key)
  return {
    name: host?.name ?? '',
    hostname: host?.hostname ?? '',
    ipAddress: host?.ipAddress ?? '',
    macAddress: host?.macAddress ?? '',
    description: host?.description ?? '',
    isVirtualMachine: host?.isVirtualMachine ?? false,
    hypervisorId: host?.hypervisorId ?? '',
    cpuCores: host?.cpuCores ? String(host.cpuCores) : '',
    memoryGiB: host?.memoryMiB ? String(Math.round((host.memoryMiB / 1024) * 100) / 100) : '',
    serialNumber: host?.serialNumber ?? '',
    jumpHostId: host?.jumpHostId ?? '',
    jumpCredentialId: host?.jumpCredentialId ?? '',
    zabbixHostId: host?.zabbixHostId ?? '',
    interfaces: host?.interfaces?.map((i) => newInterfaceDraft(i)) ?? [],
    tags: host?.tags.map((t) => newTagDraft(t.name, t.value, t.inheritable ?? true)) ?? [],
    services: services.map((s) => s.draft),
    credentials: host?.credentials.map((c) => newCredentialDraft(c, keysOf(c))) ?? [],
  }
}

/** A new host prefilled from an existing one: same details, a "(copy)" name, and its credentials'
 * secrets copied on the server (they never reach the browser). Trusted keys are not copied. */
export function toCloneDraft(source: Host): HostDraft {
  const draft = toHostDraft(source)
  return {
    ...draft,
    name: `${source.name} (copy)`,
    // A serial number and a Zabbix host belong to one machine.
    serialNumber: '',
    zabbixHostId: '',
    // The copy has the same interfaces on the same networks, but not their addresses.
    interfaces: draft.interfaces.map((i) => ({ ...i, macAddress: '', addresses: [], gatewayMac: null })),
    credentials: source.credentials.map((c, i) => ({ ...newCredentialDraft(c, draft.credentials[i].serviceKeys), id: undefined, copyFrom: c.id })),
  }
}

const blankToNull = (value: string) => (value.trim() === '' ? null : value.trim())

/** GiB as typed (e.g. "64" or "1.5") to whole MiB; unreadable text is sent as-is for the server to reject. */
function memoryMiB(gib: string): number | null {
  const text = gib.trim().replace(',', '.')
  return text === '' ? null : Math.round(Number(text) * 1024)
}

export function toHostInput(draft: HostDraft, version?: number): HostInput {
  return {
    name: draft.name.trim(),
    hostname: blankToNull(draft.hostname),
    ipAddress: blankToNull(draft.ipAddress),
    macAddress: blankToNull(draft.macAddress),
    description: blankToNull(draft.description),
    isVirtualMachine: draft.isVirtualMachine,
    hypervisorId: draft.isVirtualMachine && draft.hypervisorId ? draft.hypervisorId : null,
    cpuCores: draft.cpuCores.trim() === '' ? null : Number(draft.cpuCores),
    memoryMiB: memoryMiB(draft.memoryGiB),
    serialNumber: blankToNull(draft.serialNumber),
    jumpHostId: draft.jumpHostId || null,
    jumpCredentialId: draft.jumpHostId && draft.jumpCredentialId ? draft.jumpCredentialId : null,
    zabbixHostId: blankToNull(draft.zabbixHostId),
    // The server ignores empty interfaces and addresses, so errors keep their positions.
    interfaces: draft.interfaces.map((i) => ({
      name: blankToNull(i.name),
      macAddress: blankToNull(i.macAddress),
      networkName: blankToNull(i.networkName),
      vlanId: i.vlanId.trim() === '' ? null : Number(i.vlanId),
      addresses: i.addresses.map((a) => ({ address: a.address.trim(), natAddress: blankToNull(a.natAddress) })),
      ...(i.gatewayMac ? { gatewayMac: i.gatewayMac } : {}),
    })),
    // Rows left completely empty are ignored rather than rejected.
    tags: draft.tags
      .filter((t) => t.name.trim() || t.value.trim())
      .map((t) => ({ name: t.name.trim(), value: blankToNull(t.value), inheritable: t.inheritable })),
    services: draft.services.map((s) => ({
      protocol: s.protocol,
      port: s.port === '' ? null : Number(s.port),
      label: blankToNull(s.label),
      ...(s.protocol === 'Rdp' ? { rdpSecurity: s.rdpSecurity } : {}),
      ...(s.protocol === 'Idrac' ? { address: blankToNull(s.address) } : {}),
      ...(s.protocol === 'Ssms' || s.protocol === 'Oracle' ? { instance: blankToNull(s.instance) } : {}),
      ...serviceToolsInput(s),
    })),
    credentials: draft.credentials.map((c) => ({
      ...(c.id ? { id: c.id } : {}),
      ...(c.copyFrom ? { copyFromCredentialId: c.copyFrom } : {}),
      // Left out for all services (the default); otherwise the positions of the chosen ones.
      ...(c.serviceKeys === null ? {} : { serviceIndexes: draft.services.map((s, i) => (c.serviceKeys!.includes(s.key) ? i : -1)).filter((i) => i >= 0) }),
      label: blankToNull(c.label),
      username: blankToNull(c.username),
      domain: blankToNull(c.domain),
      notes: blankToNull(c.notes),
      // Secrets are sent exactly as typed, and only when set or explicitly cleared.
      ...(c.clearPassword ? { clearPassword: true } : c.password ? { password: c.password } : {}),
      ...(c.clearPrivateKey ? { clearPrivateKey: true } : c.privateKey.trim() ? { privateKey: c.privateKey } : {}),
      ...(c.clearSudoPassword ? { clearSudoPassword: true } : c.sudoPassword ? { sudoPassword: c.sudoPassword } : {}),
    })),
    version,
  }
}
