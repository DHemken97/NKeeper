import { DEFAULT_CAPTURE_SECONDS, type InternalScanLogin } from './types'

/** What to choose before an internal scan of Linux hosts over SSH. */
export type SshScanChoices = Required<Pick<InternalScanLogin, 'connectionCaptureSeconds' | 'installIpmitool'>>

export const DEFAULT_SSH_SCAN_CHOICES: SshScanChoices = { connectionCaptureSeconds: DEFAULT_CAPTURE_SECONDS, installIpmitool: false }
