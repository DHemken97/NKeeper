import { describe, expect, it } from 'vitest'
import { newCredentialDraft, toHostDraft, toHostInput } from './drafts'
import type { HostCredential } from './types'

const stored: HostCredential = {
  id: 'c-ops',
  label: null,
  username: 'ops',
  domain: null,
  notes: null,
  hasPassword: false,
  hasPrivateKey: true,
  hasSudoPassword: true,
}

function input(change: Partial<ReturnType<typeof newCredentialDraft>>) {
  const draft = { ...toHostDraft(null), name: 'kvm-a' }
  draft.credentials = [{ ...newCredentialDraft(stored), ...change }]
  return toHostInput(draft).credentials[0]
}

describe('a credential’s sudo password', () => {
  it('is kept as stored when left empty', () => {
    const credential = input({})
    expect(credential).not.toHaveProperty('sudoPassword')
    expect(credential).not.toHaveProperty('clearSudoPassword')
  })

  it('is sent exactly as typed', () => {
    expect(input({ sudoPassword: ' s3cret ' }).sudoPassword).toBe(' s3cret ')
  })

  it('can be removed', () => {
    expect(input({ clearSudoPassword: true, sudoPassword: 'ignored' })).toMatchObject({ clearSudoPassword: true })
    expect(input({ clearSudoPassword: true, sudoPassword: 'ignored' })).not.toHaveProperty('sudoPassword')
  })
})
