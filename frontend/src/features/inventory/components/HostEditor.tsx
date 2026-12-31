import { useMemo, useState, type FormEvent } from 'react'
import { Alert } from '../../../components/ui/Alert'
import { Button } from '../../../components/ui/Button'
import { Checkbox } from '../../../components/ui/Checkbox'
import { TextArea } from '../../../components/ui/TextArea'
import { TextField } from '../../../components/ui/TextField'
import { toFormErrors } from '../../../lib/formErrors'
import { hostsApi } from '../api/inventoryApi'
import { toCloneDraft, toHostDraft, toHostInput, type HostDraft } from '../drafts'
import { isSupportedProtocol, type Host } from '../types'
import { CredentialsEditor } from './CredentialsEditor'
import { InterfacesEditor } from './InterfacesEditor'
import { HypervisorField } from './HypervisorField'
import { JumpHostField } from './JumpHostField'
import { ZabbixHostField } from '../../zabbix/components/ZabbixHostField'
import styles from './HostPanel.module.css'
import { ServicesEditor } from './ServicesEditor'
import { inheritedTags } from '../inheritance'
import { networkNames } from '../interfaces'
import { TagEditor } from './TagEditor'

interface HostEditorProps {
  /** The host to edit, or null to create one. */
  host: Host | null
  /** When creating: start from a copy of this host. */
  cloneOf?: Host
  /** Start a new host from this one (available while editing an existing host). */
  onClone?: () => void
  knownTagNames: string[]
  knownTagValues: (name: string) => string[]
  /** Every host, to choose the one a virtual machine runs on. */
  allHosts: Host[]
  onSaved: (host: Host) => void
  onCancel: () => void
}

const FIELDS = [
  'name',
  'hostname',
  'ipAddress',
  'macAddress',
  'description',
  'cpuCores',
  'memoryMiB',
  'serialNumber',
  'hypervisorId',
  'jumpHostId',
  'jumpCredentialId',
  'zabbixHostId',
  'interfaces',
  'tags',
  'services',
  'credentials',
]

/** Create or edit a host in the details panel, including its tags, services and credentials. */
export function HostEditor({ host, cloneOf, onClone, knownTagNames, knownTagValues, allHosts, onSaved, onCancel }: HostEditorProps) {
  const [draft, setDraft] = useState<HostDraft>(() => (!host && cloneOf ? toCloneDraft(cloneOf) : toHostDraft(host)))
  // The version the draft was made from: if a scan or someone else changes the host meanwhile, saving is refused rather than undoing it.
  const [draftVersion] = useState(host?.version)
  const [fieldErrors, setFieldErrors] = useState<Record<string, string>>({})
  const [formError, setFormError] = useState<string | null>(null)
  const [saving, setSaving] = useState(false)
  // What the host would inherit with the tags and "runs on" as edited.
  const inherited = useMemo(
    () =>
      inheritedTags(
        draft.tags.filter((t) => t.name.trim()).map((t) => ({ name: t.name.trim(), value: t.value })),
        draft.isVirtualMachine ? draft.hypervisorId || null : null,
        new Map(allHosts.map((h) => [h.id, h])),
        host?.id,
      ),
    [draft.tags, draft.isVirtualMachine, draft.hypervisorId, allHosts, host?.id],
  )

  const knownNetworks = useMemo(() => networkNames(allHosts), [allHosts])

  function set<K extends keyof HostDraft>(key: K, value: HostDraft[K]) {
    setDraft((current) => ({ ...current, [key]: value }))
  }

  async function handleSubmit(event: FormEvent) {
    event.preventDefault()
    setFormError(null)

    const clientErrors: Record<string, string> = {}
    if (!draft.name.trim()) {
      clientErrors.name = 'Enter a name.'
    }
    if (!draft.hostname.trim() && !draft.ipAddress.trim()) {
      clientErrors.hostname = 'Enter a hostname or an IP address.'
    }
    if (draft.cpuCores.trim() && !/^\d+$/.test(draft.cpuCores.trim())) {
      clientErrors.cpuCores = 'Enter a whole number of cores.'
    }
    const gib = Number(draft.memoryGiB.trim().replace(',', '.'))
    if (draft.memoryGiB.trim() && !(gib > 0)) {
      clientErrors.memoryMiB = 'Enter the memory in GiB, e.g. 64 or 0.5.'
    }
    draft.interfaces.forEach((nic, index) => {
      const vlan = nic.vlanId.trim()
      if (vlan && !(/^\d+$/.test(vlan) && Number(vlan) >= 1 && Number(vlan) <= 4094)) {
        clientErrors[`interfaces[${index}].vlanId`] = 'A VLAN is a number from 1 to 4094.'
      }
      nic.addresses.forEach((a, i) => {
        if (!a.address.trim() && a.natAddress.trim()) {
          clientErrors[`interfaces[${index}].addresses[${i}].address`] = 'Enter the IP address the NAT address leads to.'
        }
      })
    })
    draft.tags.forEach((tag, index) => {
      if (!tag.name.trim() && tag.value.trim()) {
        clientErrors[`tags[${index}].name`] = 'Enter a tag name.'
      }
    })
    draft.credentials.forEach((credential, index) => {
      if (!credential.username.trim() && !credential.label.trim()) {
        clientErrors[`credentials[${index}].username`] = 'Enter a username or a label.'
      }
    })
    setFieldErrors(clientErrors)
    if (Object.keys(clientErrors).length > 0) {
      setFormError('Fix the highlighted fields and try again.')
      return
    }

    setSaving(true)
    try {
      const input = toHostInput(draft, draftVersion)
      onSaved(host ? await hostsApi.update(host.id, input) : await hostsApi.create(input))
    } catch (error) {
      const { fields, message } = toFormErrors(error, FIELDS)
      setFieldErrors(fields)
      setFormError(message ?? 'Fix the highlighted fields and try again.')
      setSaving(false)
    }
  }

  const cloning = !host && cloneOf
  const title = host ? `Edit ${host.name}` : cloning ? `Clone ${cloneOf.name}` : 'New host'

  return (
    <form
      className={styles.panel}
      onSubmit={handleSubmit}
      // Ctrl+S saves, rather than the browser saving the page.
      onKeyDown={(event) => {
        if ((event.ctrlKey || event.metaKey) && !event.altKey && event.key.toLowerCase() === 's') {
          event.preventDefault()
          if (!saving) {
            event.currentTarget.requestSubmit()
          }
        }
      }}
      noValidate
      aria-label={title}
    >
      <header className={styles.header}>
        <div className={styles.heading}>
          <h1 className={styles.title}>{title}</h1>
          {host ? null : (
            <p className={styles.subtitle}>
              {cloning
                ? 'A new host with the same details, tags, services and credentials. Change what differs, then create it.'
                : 'Add a server or device to the inventory.'}
            </p>
          )}
        </div>
      </header>

      <div className={styles.body}>
        {formError ? <Alert>{formError}</Alert> : null}

        <section className={styles.section} aria-labelledby="host-details-title">
          <h2 id="host-details-title" className={styles.sectionTitle}>
            Details
          </h2>
          <div className={styles.formGrid}>
            <TextField
              className={styles.full}
              label="Name"
              value={draft.name}
              onChange={(e) => set('name', e.target.value)}
              error={fieldErrors.name}
              maxLength={200}
              autoComplete="off"
              autoFocus
              required
            />
            <TextField
              label="Hostname"
              value={draft.hostname}
              onChange={(e) => set('hostname', e.target.value)}
              error={fieldErrors.hostname}
              placeholder="server01.example.com"
              maxLength={253}
              autoComplete="off"
              spellCheck={false}
            />
            <TextField
              label="IP address"
              value={draft.ipAddress}
              onChange={(e) => set('ipAddress', e.target.value)}
              error={fieldErrors.ipAddress}
              placeholder="10.0.0.10"
              maxLength={45}
              autoComplete="off"
              spellCheck={false}
            />
            <TextField
              label="MAC address"
              value={draft.macAddress}
              onChange={(e) => set('macAddress', e.target.value)}
              error={fieldErrors.macAddress}
              hint="Optional"
              placeholder="AA:BB:CC:DD:EE:FF"
              maxLength={32}
              autoComplete="off"
              spellCheck={false}
            />
            <TextField
              label={draft.isVirtualMachine ? 'vCPUs' : 'CPU cores'}
              value={draft.cpuCores}
              onChange={(e) => set('cpuCores', e.target.value)}
              error={fieldErrors.cpuCores}
              hint={draft.isVirtualMachine ? 'What the VM is given' : 'Logical processors (threads)'}
              inputMode="numeric"
              maxLength={6}
              autoComplete="off"
            />
            <TextField
              label="Memory (GiB)"
              value={draft.memoryGiB}
              onChange={(e) => set('memoryGiB', e.target.value)}
              error={fieldErrors.memoryMiB}
              hint={draft.isVirtualMachine ? 'What the VM is given' : 'Optional'}
              inputMode="decimal"
              maxLength={10}
              autoComplete="off"
            />
            {!draft.isVirtualMachine ? (
              <TextField
                label="Serial number"
                value={draft.serialNumber}
                onChange={(e) => set('serialNumber', e.target.value)}
                error={fieldErrors.serialNumber}
                hint="Dell: the service tag"
                maxLength={128}
                autoComplete="off"
                spellCheck={false}
              />
            ) : null}
            <TextArea
              className={styles.full}
              label="Description"
              value={draft.description}
              onChange={(e) => set('description', e.target.value)}
              error={fieldErrors.description}
              maxLength={4000}
              rows={2}
            />
            <Checkbox
              className={styles.full}
              label="Virtual machine"
              checked={draft.isVirtualMachine}
              onChange={(e) => set('isVirtualMachine', e.target.checked)}
            />
            {draft.isVirtualMachine ? (
              <HypervisorField
                hosts={allHosts.filter((h) => h.id !== host?.id)}
                value={draft.hypervisorId}
                onChange={(id) => set('hypervisorId', id)}
                error={fieldErrors.hypervisorId}
                seenAtUtc={host && host.hypervisorId === draft.hypervisorId ? host.hypervisorSeenAtUtc : null}
              />
            ) : null}
            <JumpHostField
              // A jump host has an SSH service and is reached directly; a host others go through can't use one.
              hosts={allHosts.filter((h) => h.id !== host?.id && !h.jumpHostId && h.services.some((s) => s.protocol === 'Ssh'))}
              value={draft.jumpHostId}
              credentialId={draft.jumpCredentialId}
              onChange={(jumpHostId, jumpCredentialId) => setDraft((current) => ({ ...current, jumpHostId, jumpCredentialId }))}
              error={fieldErrors.jumpHostId}
              credentialError={fieldErrors.jumpCredentialId}
            />
            <ZabbixHostField
              value={draft.zabbixHostId}
              onChange={(id) => set('zabbixHostId', id)}
              error={fieldErrors.zabbixHostId}
              suggestion={draft.name.trim() || draft.ipAddress.trim() || draft.hostname.trim()}
            />
          </div>
        </section>

        <section className={styles.section}>
          <InterfacesEditor
            value={draft.interfaces}
            onChange={(interfaces) => set('interfaces', interfaces)}
            knownNetworks={knownNetworks}
            errors={fieldErrors}
          />
        </section>

        <section className={styles.section}>
          <TagEditor
            value={draft.tags}
            onChange={(tags) => set('tags', tags)}
            knownNames={knownTagNames}
            knownValues={knownTagValues}
            errors={fieldErrors}
            inherited={inherited}
          />
        </section>

        <section className={styles.section}>
          <ServicesEditor
            value={draft.services}
            onChange={(services) => set('services', services)}
            errors={fieldErrors}
            dropped={(host ?? cloneOf)?.services.filter((s) => !isSupportedProtocol(s.protocol))}
          />
        </section>

        <section className={styles.section}>
          <CredentialsEditor
            value={draft.credentials}
            onChange={(credentials) => set('credentials', credentials)}
            errors={fieldErrors}
            services={draft.services}
          />
        </section>
      </div>

      <footer className={styles.footer}>
        {host && onClone ? (
          <Button variant="secondary" onClick={onClone} disabled={saving}>
            Clone host
          </Button>
        ) : null}
        <Button variant="secondary" onClick={onCancel} disabled={saving}>
          Cancel
        </Button>
        <Button type="submit" loading={saving} title="Save (Ctrl+S)" aria-keyshortcuts="Control+S">
          {host ? 'Save changes' : 'Create host'}
        </Button>
      </footer>
    </form>
  )
}
