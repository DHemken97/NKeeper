import { Checkbox } from '../../../components/ui/Checkbox'
import type { SshScanChoices } from '../sshScanChoices'
import { DEFAULT_CAPTURE_SECONDS } from '../types'
import styles from './ScanDialog.module.css'

const CAPTURE_CHOICES = [
  { seconds: 0, label: 'don’t watch (no network capture)' },
  { seconds: DEFAULT_CAPTURE_SECONDS, label: `${DEFAULT_CAPTURE_SECONDS} seconds` },
  { seconds: 60, label: '1 minute' },
  { seconds: 120, label: '2 minutes' },
  { seconds: 300, label: '5 minutes' },
]

/** The options single and bulk internal scans share. */
export function SshScanOptions({ value, onChange }: { value: SshScanChoices; onChange: (value: SshScanChoices) => void }) {
  return (
    <>
      <fieldset className={styles.group}>
        <legend className={styles.heading}>Dependency map</legend>
        <label className={styles.choice}>
          Watch new outgoing connections for
          <select
            value={value.connectionCaptureSeconds}
            onChange={(e) => onChange({ ...value, connectionCaptureSeconds: Number(e.target.value) })}
            aria-label="Watch new outgoing connections for"
          >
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
        <legend className={styles.heading}>Dell iDRAC</legend>
        <Checkbox
          label="Install ipmitool if it’s missing"
          checked={value.installIpmitool}
          onChange={(e) => onChange({ ...value, installIpmitool: e.target.checked })}
        />
        <p className={styles.muted}>
          Physical PowerEdge servers running Linux only, as root: reading the iDRAC’s IP address needs it. It’s installed from the server’s own
          package sources, and the IPMI driver is loaded until the next restart if it isn’t yet. Otherwise a scan changes nothing on the host.
        </p>
      </fieldset>
    </>
  )
}
