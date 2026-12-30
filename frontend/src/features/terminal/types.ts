/**
 * Protocols NKeeper opens sessions for. kvm: a hypervisor's VM list; spice and vmvnc: one VM's
 * console (vnc is a VNC server reached through guacd); kvmvm: a libvirt VM's console being looked
 * up (it becomes spice or vmvnc); pvevnc: a Proxmox VM's console; idrac: a server's status and power over
 * Redfish; idracconsole: its iDRAC's HTML5 virtual console (RACADM is an ssh session); storage: a
 * host's iSCSI, multipath and DRBD over SSH; eventlog: a Windows host's event logs over WMI; journal: its
 * systemd journal; selinux: its SELinux policies and denials; connections: its open connections (ss); mssql: a SQL Server instance (query windows,
 * object explorer, blocking manager).
 */
export type SessionProtocol =
  | 'ssh'
  | 'telnet'
  | 'sftp'
  | 'storage'
  | 'eventlog'
  | 'journal'
  | 'selinux'
  | 'connections'
  | 'rdp'
  | 'rpc'
  | 'vnc'
  | 'web'
  | 'kvm'
  | 'kvmvm'
  | 'spice'
  | 'vmvnc'
  | 'pvevnc'
  | 'idrac'
  | 'idracconsole'
  | 'mssql'
  | 'oracle'
  | 'ase'
  | 'rs'

/** What the browser asks the server to connect to. Secrets for saved credentials stay on the server. */
export interface SessionRequest {
  hostId: string
  /** Index into the host's ordered services. */
  serviceIndex: number
  credentialId?: string
  /**
   * One-off login typed into the prompt. SSH/RDP/VNC send it once and drop it; a KVM tab keeps it
   * (in memory, for the tab's lifetime) to open VM consoles.
   */
  oneOff?: { username: string; password: string; domain?: string }
  /** RDP: log in as the user's own domain account, which they signed in to NKeeper with. The password stays on the server. */
  useSignIn?: boolean
  /** For VM consoles: the virtual machine on the KVM host (its libvirt UUID or Proxmox VM ID). */
  vm?: { id: string; name: string }
  /** SSH to a Proxmox node: enter this guest (its VM ID) with `pct enter` (or `qm terminal`) instead of staying on the node. */
  proxmoxGuest?: number
}

/** An open session tab. */
export interface RemoteSession {
  id: string
  hostId: string
  protocol: SessionProtocol
  /** Tab title, e.g. "sql01". */
  title: string
  /** e.g. "SSH · root". */
  detail: string
  request: SessionRequest
}

/** The server's identity, shown for trust on first use (an SSH host key or an RDP certificate). */
export interface HostKeyMessage {
  type: 'hostKey'
  status: 'unknown' | 'changed'
  kind: 'ssh' | 'certificate'
  port: number
  algorithm: string
  fingerprint: string
  trustedFingerprint?: string
  /** Certificates only. */
  subject?: string
  expires?: string
}

/** Control messages from the server (see backend RemoteSessions/SessionProtocol.cs). */
export type ServerMessage =
  | { type: 'status'; status: 'connecting'; target: string }
  /** uploadId (RDP): where to upload files for this session; absent when the server isn't set up for it. */
  | { type: 'connected'; target: string; uploadId?: string | null }
  | HostKeyMessage
  | { type: 'error'; code: string; message: string }
  | { type: 'closed'; message: string }

/** Where a session is in its life; shared by the SSH and RDP views. */
export type SessionPhase =
  | { kind: 'connecting'; target?: string }
  | { kind: 'hostKey'; prompt: HostKeyMessage; target?: string }
  | { kind: 'connected'; target: string }
  /** Ended with an error; a normal end closes the tab instead. */
  | { kind: 'ended'; message: string; code?: string; target?: string }
