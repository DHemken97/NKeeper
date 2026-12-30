/** Mirrors the API's ServiceProtocol enum (serialized as these exact strings). */
export const SERVICE_PROTOCOLS = [
  'Ssh',
  'Rdp',
  'Vnc',
  'Ssms',
  'Telnet',
  'Sftp',
  'Ftp',
  'Http',
  'Https',
  'WinRm',
  'PowerShell',
  'Rpc',
  'Kvm',
  'Idrac',
  'Proxmox',
  'Oracle',
  'Ase',
  'RepServer',
  'Other',
] as const

export type ServiceProtocol = (typeof SERVICE_PROTOCOLS)[number]

/**
 * The service types NKeeper can connect with, in the order the editor offers them. The others are
 * only read: older versions and imports may have stored them, but they can't be added any more.
 */
export const SUPPORTED_PROTOCOLS: readonly ServiceProtocol[] = ['Ssh', 'Telnet', 'Rdp', 'Rpc', 'Vnc', 'Http', 'Https', 'Kvm', 'Proxmox', 'Idrac', 'Ssms', 'Oracle', 'Ase', 'RepServer']

export function isSupportedProtocol(protocol: ServiceProtocol): boolean {
  return SUPPORTED_PROTOCOLS.includes(protocol)
}

export const PROTOCOL_INFO: Record<ServiceProtocol, { label: string; name: string; defaultPort?: number }> = {
  Ssh: { label: 'SSH', name: 'SSH', defaultPort: 22 },
  Rdp: { label: 'RDP', name: 'Remote Desktop (RDP)', defaultPort: 3389 },
  Vnc: { label: 'VNC', name: 'VNC', defaultPort: 5900 },
  // Stored as "Ssms" from when it launched SSMS; NKeeper now has its own query window and explorer.
  Ssms: { label: 'MS SQL', name: 'Microsoft SQL Server', defaultPort: 1433 },
  Telnet: { label: 'Telnet', name: 'Telnet', defaultPort: 23 },
  Sftp: { label: 'SFTP', name: 'SFTP', defaultPort: 22 },
  Ftp: { label: 'FTP', name: 'FTP', defaultPort: 21 },
  Http: { label: 'HTTP', name: 'Web (HTTP)', defaultPort: 80 },
  Https: { label: 'HTTPS', name: 'Web (HTTPS)', defaultPort: 443 },
  WinRm: { label: 'WinRM', name: 'WinRM', defaultPort: 5985 },
  PowerShell: { label: 'PowerShell', name: 'PowerShell Remoting', defaultPort: 5985 },
  Rpc: { label: 'RPC', name: 'Windows RPC', defaultPort: 135 },
  Kvm: { label: 'KVM', name: 'KVM / libvirt (over SSH)', defaultPort: 22 },
  Idrac: { label: 'iDRAC', name: 'Dell iDRAC (Redfish, console, RACADM)', defaultPort: 443 },
  Proxmox: { label: 'Proxmox', name: 'Proxmox VE (web interface, VM consoles)', defaultPort: 8006 },
  Oracle: { label: 'Oracle', name: 'Oracle Database', defaultPort: 1521 },
  Ase: { label: 'SAP ASE', name: 'SAP ASE (Sybase)', defaultPort: 5000 },
  RepServer: { label: 'Rep Server', name: 'SAP Replication Server', defaultPort: 11752 },
  Other: { label: 'Other', name: 'Other' },
}

/** A Zabbix-style tag, e.g. { name: 'env', value: 'production' }. */
export interface HostTag {
  name: string
  value: string | null
  /** Whether VMs running on the host inherit it (unless they have a tag of that name). Defaults to true. */
  inheritable?: boolean
}

/** A tag a VM inherits from the host it runs on (or that host's own hypervisor). */
export interface InheritedTag extends HostTag {
  fromHostId: string
  fromHostName: string
}

/** How an RDP connection is secured. Legacy RDP security (no TLS) is never offered. */
export type RdpSecurity = 'Auto' | 'Nla' | 'Tls'

export const RDP_SECURITY_INFO: Record<RdpSecurity, { label: string; description: string }> = {
  Auto: { label: 'Automatic', description: 'NLA when the server offers it, otherwise TLS' },
  Nla: { label: 'NLA only', description: 'Network Level Authentication, the Windows default' },
  Tls: { label: 'TLS only', description: 'For servers without NLA, such as xrdp' },
}

export interface HostService {
  protocol: ServiceProtocol
  port: number | null
  label: string | null
  /** RDP services only. */
  rdpSecurity?: RdpSecurity | null
  /** iDRAC services only: the iDRAC's own IP address (or hostname), where it is reached instead of the host's. */
  address?: string | null
  /** SQL Server services only: the named instance (e.g. "SQLEXPRESS"); null for the default instance. */
  instance?: string | null
  /** The service's ID, from the API (credentials name the services they're used with). Not sent back. */
  id?: string | null
  /** Which of its tools the menus offer (see SERVICE_TOOLS); null or absent for all of them. */
  tools?: string[] | null
}

/** A tool that can be turned on and off for a service. */
export type ServiceTool = 'files' | 'storage' | 'journal' | 'selinux' | 'connections' | 'eventlog'

/** The tools of each type of service, as the editor offers them. */
export const SERVICE_TOOLS: Partial<Record<ServiceProtocol, { tool: ServiceTool; label: string }[]>> = {
  Ssh: [
    { tool: 'files', label: 'Files' },
    { tool: 'storage', label: 'Storage' },
    { tool: 'journal', label: 'Journal' },
    { tool: 'selinux', label: 'SELinux' },
    { tool: 'connections', label: 'Connection Monitor' },
  ],
  Rpc: [{ tool: 'eventlog', label: 'Event Log Viewer' }],
}

/** Whether the menus offer this tool on this service. */
export function hasTool(service: Pick<HostService, 'tools'>, tool: ServiceTool): boolean {
  return service.tools == null || service.tools.includes(tool)
}

/** A credential as returned by the API. Secrets are never included, only whether they are set. */
export interface HostCredential {
  id: string
  label: string | null
  username: string | null
  domain: string | null
  notes: string | null
  hasPassword: boolean
  hasPrivateKey: boolean
  /** Whether it has a separate password for sudo (absent from older servers). */
  hasSudoPassword?: boolean
  /** The services (their IDs) this credential is used with; null or absent for all of them. */
  serviceIds?: string[] | null
}

/** An SSH host key or RDP certificate the users trusted for one of the host's ports. */
export interface TrustedKey {
  protocol: ServiceProtocol
  port: number
  /** SSH: the key algorithm, e.g. "ssh-ed25519". RDP: "x509". */
  algorithm: string
  /** SHA-256. SSH: unpadded base64 (as OpenSSH prints it). RDP: colon-separated hex. */
  fingerprint: string
  trustedAtUtc: string
}

/** An IP address of a network interface. */
export interface HostInterfaceAddress {
  /** With its prefix length when known: "10.0.0.5/24". */
  address: string
  /** The address it's reached on from elsewhere, through NAT. */
  natAddress: string | null
}

/** A network interface of a host, and the network it's on. NKeeper connects to the host's own `ipAddress`. */
export interface HostInterface {
  /** What the system calls it, e.g. "eth0"; null when only the hypervisor knows of it. */
  name: string | null
  macAddress: string | null
  /** The network it's on, as the users call it, e.g. "Office LAN". */
  networkName: string | null
  vlanId: number | null
  addresses: HostInterfaceAddress[]
  /** The MAC address of the network's default gateway, found by scans: it tells networks with the same addresses apart. */
  gatewayMac?: string | null
}

export interface Host {
  id: string
  name: string
  hostname: string | null
  ipAddress: string | null
  macAddress: string | null
  description: string | null
  /** A virtual machine (guest) rather than physical hardware. */
  isVirtualMachine: boolean
  /** For a VM: the host it runs on (a KVM or Proxmox node), when known. */
  hypervisorId: string | null
  /** The VM's identity on its hypervisor, recorded by scans, e.g. "libvirt:<uuid>" or "proxmox:<cluster>/<vmid>". */
  virtualMachineId: string | null
  /** When a scan last found the VM on that host; null when it was linked by hand. */
  hypervisorSeenAtUtc: string | null
  /** Logical processors, or a VM's vCPUs. */
  cpuCores: number | null
  /** Memory in MiB (a VM's: what it's given). */
  memoryMiB: number | null
  /** The hardware's serial number (a Dell service tag). */
  serialNumber: string | null
  /** The host this one is reached through (a bastion), over SSH. */
  jumpHostId: string | null
  /** Which of the jump host's credentials to sign in to it with; null means its first usable one. */
  jumpCredentialId: string | null
  /** The host's ID in Zabbix, when it's linked to one. */
  zabbixHostId: string | null
  /** Absent from older servers. */
  interfaces?: HostInterface[]
  tags: HostTag[]
  /** Worked out in the browser from the loaded hosts (see inheritance.ts); not sent by the API. */
  inheritedTags?: InheritedTag[]
  services: HostService[]
  credentials: HostCredential[]
  trustedKeys: TrustedKey[]
  createdAtUtc: string
  updatedAtUtc: string
  version: number
  /** Whether the signed-in user may edit and delete this host. */
  canManage: boolean
}

/**
 * A credential in a save request. Send `id` to update an existing one (credentials left out are
 * deleted). Omit `password`/`privateKey` to keep the stored secret; set `clear…` to remove it.
 */
export interface HostCredentialInput {
  id?: string
  label: string | null
  username: string | null
  domain: string | null
  notes: string | null
  password?: string
  clearPassword?: boolean
  privateKey?: string
  clearPrivateKey?: boolean
  sudoPassword?: string
  clearSudoPassword?: boolean
  /** New credential starting from another credential's stored secrets (cloning a host). */
  copyFromCredentialId?: string
  /** The services (positions in the request's list) it's used with; null for all of them. */
  serviceIndexes?: number[] | null
}

export interface HostInput {
  name: string
  hostname: string | null
  ipAddress: string | null
  macAddress: string | null
  description: string | null
  isVirtualMachine: boolean
  hypervisorId: string | null
  cpuCores: number | null
  memoryMiB: number | null
  serialNumber: string | null
  jumpHostId: string | null
  jumpCredentialId: string | null
  zabbixHostId: string | null
  /** Left out, the host's are kept. */
  interfaces?: HostInterface[]
  tags: HostTag[]
  services: HostService[]
  credentials: HostCredentialInput[]
  version?: number
}

/** "DOMAIN\user", "user" or null. */
export function formatAccount(credential: Pick<HostCredential, 'username' | 'domain'>): string | null {
  if (!credential.username) {
    return null
  }
  return credential.domain ? `${credential.domain}\\${credential.username}` : credential.username
}

/** Memory for people: "512 GiB", "1.5 GiB", "512 MiB". */
export function formatMemory(mib: number): string {
  if (mib < 1024) {
    return `${mib} MiB`
  }
  const gib = mib / 1024
  return `${Number.isInteger(gib) ? gib : gib.toFixed(gib < 10 ? 2 : 1).replace(/\.?0+$/, '')} GiB`
}

/** The latest check of one of a host's services, from the NKeeper server. */
export interface ServiceCheck {
  hostId: string
  protocol: ServiceProtocol
  port: number
  /** The address checked when it isn't the host's (an iDRAC's). */
  address: string | null
  isUp: boolean
  latencyMs: number | null
  error: string | null
  checkedAtUtc: string
  /** When it went down, in the current run of failed checks. */
  downSinceUtc: string | null
  certificateExpiresUtc: string | null
  certificateSubject: string | null
}

/** All of a host's checked services up, some down, or all down. */
export type HostHealth = 'up' | 'partial' | 'down'

export function hostHealth(checks: ServiceCheck[] | undefined): HostHealth | undefined {
  if (!checks || checks.length === 0) {
    return undefined
  }
  const up = checks.filter((c) => c.isUp).length
  return up === checks.length ? 'up' : up === 0 ? 'down' : 'partial'
}

/** The check of a service, matched by protocol, port (or its default) and address. */
export function checkFor(checks: ServiceCheck[] | undefined, service: HostService): ServiceCheck | undefined {
  const port = service.port ?? PROTOCOL_INFO[service.protocol].defaultPort
  return checks?.find((c) => c.protocol === service.protocol && c.port === port && (c.address ?? null) === (service.address ?? null))
}

/** Certificates expiring within this many days are flagged. */
export const CERTIFICATE_WARNING_DAYS = 30

/** Whole days until a certificate expires (negative once it has). */
export function daysUntil(date: string, now = Date.now()): number {
  return Math.floor((new Date(date).getTime() - now) / (24 * 3600 * 1000))
}

/** "env: production", or just "backup" for a tag without a value. */
export function formatTag(tag: HostTag): string {
  return tag.value ? `${tag.name}: ${tag.value}` : tag.name
}

/** The address NKeeper connects to (and shows, copies and opens): the IP address when set, else the hostname. */
export function primaryAddress(host: Pick<Host, 'hostname' | 'ipAddress'>): string {
  return host.ipAddress ?? host.hostname ?? ''
}

/** Importing an mRemoteNG connection file (confCons.xml or an mRemoteNG XML export). */
export interface HostImportInput {
  /** The file's text. */
  content: string
  /** Only when one was set in mRemoteNG. */
  masterPassword?: string
  /** Add connections that match no host (by name). */
  add: boolean
  /** Update hosts that match a connection with its details. */
  update: boolean
  /** Delete hosts that match no connection in the file. */
  delete: boolean
  /** Report what would change without saving. */
  dryRun: boolean
}

/** What an import did (or, for a dry run, would do), by host name. */
export interface HostImportResult {
  dryRun: boolean
  added: string[]
  updated: string[]
  unchanged: string[]
  deleted: string[]
  skipped: { name: string; reason: string }[]
  warnings: string[]
}

/** A listening (internal scan) or open (external scan) TCP port; `protocol` is set when it can be an NKeeper service. */
export interface ScannedPort {
  port: number
  name: string | null
  protocol: ServiceProtocol | null
  /** A SQL Server instance's port: its named instance (null for the default instance). */
  instance?: string | null
}

/** A local account that can log in, found by an internal scan. */
export interface ScannedUser {
  username: string
  uid: number
  fullName: string | null
  shell: string
}

/** A VM or container found on a scanned hypervisor (or its Proxmox cluster), with what NKeeper matched it to. */
export interface ScannedGuest {
  platform: 'libvirt' | 'proxmox-qemu' | 'proxmox-lxc'
  virtualMachineId: string
  name: string
  /** libvirt's state ("running", "shut off"…); null for Proxmox. */
  state: string | null
  /** The Proxmox node it's on; null for libvirt (the scanned host). */
  node: string | null
  onScannedHost: boolean
  macAddresses: string[]
  /** IP addresses it was seen with (libvirt leases and ARP, Proxmox static configuration). */
  addresses: string[]
  guestHostId: string | null
  guestHostName: string | null
  matchedBy: 'id' | 'mac' | 'name' | null
  hypervisorHostId: string | null
  hypervisorHostName: string | null
  /** Linking the guest to that host would change something (including what it's given). */
  linkProposed: boolean
  /** The vCPUs the hypervisor gives it, when known. */
  cpuCores: number | null
  /** The memory the hypervisor gives it, in MiB, when known. */
  memoryMiB: number | null
  note: string | null
  /** For a guest that isn't in NKeeper: the host that could be added for it (null without an address). */
  newHost: ProposedHost | null
  /** The network interfaces the hypervisor gives it, with their VLANs. */
  interfaces?: HostInterface[]
  /** Why a host NKeeper has with this name was taken to be a different VM (e.g. another site's "zproxy"). */
  namesake: string | null
}

/** A host NKeeper has running on the scanned hypervisor (or another node of its cluster) that the scan didn't find there. */
export interface MissingGuest {
  hostId: string
  name: string
  /** The host NKeeper has it running on. */
  hypervisorHostId: string
  hypervisorHostName: string
  canManage: boolean
}

/** Another node of the scanned Proxmox node's cluster (from corosync), with what NKeeper matched it to. */
export interface ScannedClusterNode {
  name: string
  /** The address corosync reaches it on: an IP address or a hostname. */
  address: string | null
  /** From the scanned node's neighbour table, when it has the node's address. */
  macAddress: string | null
  hostId: string | null
  hostName: string | null
  matchedBy: 'mac' | 'ip' | 'hostname' | 'name' | null
  /** For a node that isn't in NKeeper: the host that could be added for it. */
  newHost: ProposedHost | null
  note: string | null
  /** A node NKeeper has that lacks the cluster tag, and the user may add it. */
  tagProposed: boolean
}

/** A host a scan could add for a VM or container NKeeper doesn't have yet. */
export interface ProposedHost {
  name: string
  hostname: string | null
  ipAddress: string | null
  macAddress: string | null
  description: string
}

/**
 * A machine seen in the scanned host's neighbour (ARP/NDP) table, matched to an NKeeper host.
 * Learned passively — nothing was probed — so it fills in the network without a loud scan.
 */
export interface ScannedNeighbor {
  ipAddress: string
  macAddress: string | null
  /** The NKeeper host it already is, when one matched. */
  hostId: string | null
  hostName: string | null
  matchedBy: 'mac' | 'ip' | null
  /** For a neighbour that isn't in NKeeper: the host that could be added for it. */
  newHost: ProposedHost | null
  note: string | null
}

/** A host to add from a scan, linked to the host it runs on. */
export interface ScannedHostInput extends ProposedHost {
  hypervisorId: string
  virtualMachineId: string
  cpuCores?: number | null
  memoryMiB?: number | null
  interfaces?: HostInterface[]
}

/** What a scan found. Nothing is saved until the user applies findings to the host. */
export interface ScanFindings {
  hostname: string | null
  /** The address the host was reached on. */
  ipAddress: string | null
  macAddress: string | null
  operatingSystem: string | null
  ports: ScannedPort[]
  isKvmHost: boolean
  /** Internal scans only. */
  users: ScannedUser[]
  notes: string[]
  /** Internal scans: what the host itself runs under (e.g. "kvm", "vmware"), or null for hardware. */
  virtualization: string | null
  /** Internal scans of hypervisors: their VMs and containers. */
  guests: ScannedGuest[]
  /** Internal scans: machines in the host's neighbour (ARP/NDP) table. */
  neighbors: ScannedNeighbor[]
  /** Internal scans of hypervisors: hosts linked to it that the scan didn't find (empty when its VM list couldn't be read). */
  missingGuests?: MissingGuest[]
  /** Internal scans of Proxmox nodes in a cluster: its other nodes. */
  clusterNodes?: ScannedClusterNode[]
  /** Internal scans of Proxmox nodes in a cluster: the cluster's name. */
  proxmoxCluster?: string | null
  /** Internal scans: logical processors. */
  cpuCores: number | null
  /** Internal scans: memory in MiB. */
  memoryMiB: number | null
  /** Internal scans of physical hardware: the serial number. */
  serialNumber: string | null
  /** Internal scans: the host's network interfaces that have an address. */
  interfaces?: HostInterface[]
  /** Internal scans of physical Dell servers running Linux: their iDRAC's IP address. */
  idracAddress?: string | null
  /** Internal scans of Linux hosts: outgoing connections found (the host's, and its guests'), as recorded. */
  connections?: ScannedConnection[]
  /** Internal scans of Linux hosts: connections to addresses outside Settings ▸ Limits' networks, not recorded. */
  connectionsOutsideNetworks?: number
}

/** An outgoing connection a scan found, and the host it was recorded on. */
export interface ScannedConnection {
  /** The guest that made it; null for the scanned host. */
  virtualMachineId: string | null
  targetAddress: string
  port: number
  transport: 'tcp' | 'udp'
  /** "socket": open during the scan; "capture": seen starting while the scan watched. */
  method: 'socket' | 'capture'
  service: string | null
  /** The host it was recorded on; null when it wasn't (a guest NKeeper doesn't have). */
  hostId: string | null
  hostName: string | null
}

/** An outgoing connection a host was seen making, as scans recorded it (the dependency map). */
export interface HostConnection {
  /** The host that made it (the client). */
  hostId: string
  targetAddress: string
  port: number
  transport: 'tcp' | 'udp'
  service: string | null
  firstSeenUtc: string
  lastSeenUtc: string
  /** How many scans saw it. */
  timesSeen: number
}

/** Where a VM runs, as a scan of its hypervisor found it. */
export interface HypervisorLink {
  guestId: string
  hypervisorId: string
  virtualMachineId?: string
  /** What the hypervisor gives it; kept when omitted. */
  cpuCores?: number | null
  memoryMiB?: number | null
  interfaces?: HostInterface[]
}

export interface ScanResponse {
  status: 'ready' | 'trustRequired'
  findings: ScanFindings | null
  hostKey: { algorithm: string; fingerprint: string } | null
}

/** How an internal scan logs in: a saved credential, or a one-off username and password. */
/** How long an internal scan of a Linux host watches for new outgoing connections, unless told otherwise. */
export const DEFAULT_CAPTURE_SECONDS = 20

export interface InternalScanLogin {
  serviceIndex: number
  credentialId?: string
  username?: string
  password?: string
  /** RPC (Windows) scans only. */
  domain?: string
  /** Linux scans: seconds to watch for new outgoing connections (0: only those open during the scan). */
  connectionCaptureSeconds?: number
  /** Linux scans of physical PowerEdge servers: install ipmitool if it's missing, to read the iDRAC's address. */
  installIpmitool?: boolean
}

/**
 * The same changes to many hosts: tags are removed, then set (replacing every value of the name), then added;
 * then the host they run on, services (a host that already has one, same type and port, keeps its own), and credentials.
 */
export interface BulkHostUpdateInput {
  hostIds: string[]
  addTags: HostTag[]
  setTags: HostTag[]
  /** A null value removes every value of the tag. */
  removeTags: HostTag[]
  /** Set or (with a null id) clear the host the VMs run on; omit to leave it. */
  hypervisor?: { hypervisorId: string | null }
  /** Without a port, every service of the type. Removed before services are added. */
  removeServices?: { protocol: ServiceProtocol; port: number | null }[]
  addServices?: HostService[]
  /** Credentials are removed, then changed, then added. */
  removeCredentials?: BulkCredentialMatch[]
  updateCredentials?: BulkCredentialUpdate[]
  /** Services of these types are taken off the matching credentials (one used with all services keeps the others). */
  removeCredentialServices?: (BulkCredentialMatch & { protocols: ServiceProtocol[] })[]
  /** A host that already has the account keeps its own. */
  addCredentials?: HostCredentialInput[]
}

/** Credentials of a host by username (and domain; any when null) and/or label, ignoring case. */
export interface BulkCredentialMatch {
  username?: string | null
  domain?: string | null
  label?: string | null
}

/** New secrets for the matching credentials. */
export interface BulkCredentialUpdate extends BulkCredentialMatch {
  password?: string
  clearPassword?: boolean
  privateKey?: string
  clearPrivateKey?: boolean
  sudoPassword?: string
  clearSudoPassword?: boolean
}

/** A network the NKeeper server is on, suggested as a network scan's target. */
export interface LocalNetwork {
  subnet: string
  interface: string
  address: string
}

/** A machine a network scan found, with what it learned about it and the NKeeper host it already is. */
export interface DiscoveredDevice {
  ipAddress: string
  macAddress: string | null
  /** The network card's maker, for known prefixes (mostly virtual machines). */
  vendor: string | null
  /** The MAC address is a virtual machine's (or container's). */
  isVirtual: boolean
  /** The best name found (reverse DNS, then NetBIOS, then certificates). */
  hostname: string | null
  /** Every name found, with its source, e.g. "server01 (NetBIOS)". */
  names: string[]
  operatingSystem: string | null
  ttl: number | null
  /** How it was found: "ping", "tcp" and/or "arp". */
  respondedTo: string[]
  ports: ScannedPort[]
  /** What its services said: banners, page titles, certificates, its workgroup. */
  details: string[]
  hostId: string | null
  matchedHostName: string | null
  matchedBy: 'mac' | 'ip' | 'hostname' | null
  /** For a machine NKeeper doesn't have: the host that could be added for it. */
  newHost: ProposedHost | null
}

/** A network scan's progress and findings so far. */
export interface NetworkScan {
  id: string
  subnet: string
  state: 'running' | 'finished' | 'cancelled' | 'failed'
  total: number
  done: number
  devices: DiscoveredDevice[]
  notes: string[]
  startedAtUtc: string
  finishedAtUtc: string | null
  message: string | null
}
