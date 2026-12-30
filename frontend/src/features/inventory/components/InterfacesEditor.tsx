import { useId } from 'react'
import { Button } from '../../../components/ui/Button'
import { newAddressDraft, newInterfaceDraft, type AddressDraft, type InterfaceDraft } from '../drafts'
import styles from './InterfacesEditor.module.css'
import listStyles from './ListEditor.module.css'

interface InterfacesEditorProps {
  value: InterfaceDraft[]
  onChange: (interfaces: InterfaceDraft[]) => void
  /** Network names already used across the inventory, offered as suggestions. */
  knownNetworks: string[]
  /** Field errors, keyed like "interfaces[0].addresses[1].address". */
  errors: Record<string, string>
}

/** The most the server takes. */
const MAX_INTERFACES = 100
const MAX_ADDRESSES = 50

/** A host's network interfaces: the network each is on, and its IP addresses. */
export function InterfacesEditor({ value, onChange, knownNetworks, errors }: InterfacesEditorProps) {
  const id = useId()
  const networksId = `${id}-networks`

  function update(key: number, patch: Partial<InterfaceDraft>) {
    onChange(value.map((nic) => (nic.key === key ? { ...nic, ...patch } : nic)))
  }

  function updateAddress(nic: InterfaceDraft, key: number, patch: Partial<AddressDraft>) {
    update(nic.key, { addresses: nic.addresses.map((a) => (a.key === key ? { ...a, ...patch } : a)) })
  }

  return (
    <fieldset className={listStyles.fieldset}>
      <legend className={listStyles.legend}>Network interfaces</legend>
      <p className={listStyles.hint}>
        Every network the host is on, with one or more IP addresses each. NKeeper still connects to the <em>IP address</em> above. Use the same
        network name on every host in a network, e.g. <code>Office LAN</code>. The NAT address is the one an IP is reached on from outside, if a
        firewall translates it.
      </p>

      <datalist id={networksId}>
        {knownNetworks.map((name) => (
          <option key={name} value={name} />
        ))}
      </datalist>

      {value.length === 0 ? <p className={listStyles.empty}>No interfaces yet. Type them in, or scan the host to find them.</p> : null}

      <ol className={listStyles.list}>
        {value.map((nic, index) => {
          const position = `interface ${index + 1}`
          const path = `interfaces[${index}]`
          const fields = ['name', 'networkName', 'vlanId', 'macAddress', 'addresses'].map((f) => errors[`${path}.${f}`]).filter(Boolean)
          return (
            <li key={nic.key} className={styles.interface}>
              <div className={styles.head}>
                <label className={styles.field}>
                  <span>Interface</span>
                  <input
                    className={listStyles.input}
                    value={nic.name}
                    onChange={(event) => update(nic.key, { name: event.target.value })}
                    placeholder="eth0"
                    maxLength={128}
                    aria-label={`Name of ${position}`}
                    aria-invalid={errors[`${path}.name`] ? true : undefined}
                    autoComplete="off"
                    spellCheck={false}
                  />
                </label>
                <label className={styles.field}>
                  <span>Network name</span>
                  <input
                    className={listStyles.input}
                    value={nic.networkName}
                    onChange={(event) => update(nic.key, { networkName: event.target.value })}
                    placeholder="Office LAN"
                    list={networksId}
                    maxLength={100}
                    aria-label={`Network name of ${position}`}
                    aria-invalid={errors[`${path}.networkName`] ? true : undefined}
                    autoComplete="off"
                  />
                </label>
                <label className={styles.field}>
                  <span>VLAN</span>
                  <input
                    className={listStyles.input}
                    value={nic.vlanId}
                    onChange={(event) => update(nic.key, { vlanId: event.target.value })}
                    inputMode="numeric"
                    maxLength={4}
                    aria-label={`VLAN of ${position}`}
                    aria-invalid={errors[`${path}.vlanId`] ? true : undefined}
                    autoComplete="off"
                  />
                </label>
                <label className={styles.field}>
                  <span>MAC address</span>
                  <input
                    className={listStyles.input}
                    value={nic.macAddress}
                    onChange={(event) => update(nic.key, { macAddress: event.target.value })}
                    maxLength={32}
                    aria-label={`MAC address of ${position}`}
                    aria-invalid={errors[`${path}.macAddress`] ? true : undefined}
                    autoComplete="off"
                    spellCheck={false}
                  />
                </label>
                <button
                  type="button"
                  className={listStyles.iconButton}
                  onClick={() => onChange(value.filter((i) => i.key !== nic.key))}
                  aria-label={`Remove ${position}`}
                >
                  ×
                </button>
              </div>
              {fields.map((message) => (
                <p key={message} className={listStyles.error}>
                  {message}
                </p>
              ))}

              <ul className={styles.addresses}>
                {nic.addresses.map((a, i) => {
                  const which = `IP address ${i + 1} of ${position}`
                  const addressError = errors[`${path}.addresses[${i}].address`]
                  const natError = errors[`${path}.addresses[${i}].natAddress`]
                  return (
                    <li key={a.key} className={styles.address}>
                      <label className={styles.field}>
                        <span>IP address</span>
                        <input
                          className={listStyles.input}
                          value={a.address}
                          onChange={(event) => updateAddress(nic, a.key, { address: event.target.value })}
                          placeholder="10.0.0.5/24"
                          maxLength={49}
                          aria-label={which}
                          aria-invalid={addressError ? true : undefined}
                          autoComplete="off"
                          spellCheck={false}
                        />
                      </label>
                      <label className={styles.field}>
                        <span>NAT address</span>
                        <input
                          className={listStyles.input}
                          value={a.natAddress}
                          onChange={(event) => updateAddress(nic, a.key, { natAddress: event.target.value })}
                          placeholder="Optional"
                          maxLength={45}
                          aria-label={`NAT address for ${which}`}
                          aria-invalid={natError ? true : undefined}
                          autoComplete="off"
                          spellCheck={false}
                        />
                      </label>
                      <button
                        type="button"
                        className={listStyles.iconButton}
                        onClick={() => update(nic.key, { addresses: nic.addresses.filter((other) => other.key !== a.key) })}
                        aria-label={`Remove ${which}`}
                      >
                        ×
                      </button>
                      {addressError || natError ? <p className={listStyles.error}>{addressError ?? natError}</p> : null}
                    </li>
                  )
                })}
              </ul>
              <div>
                <Button
                  variant="ghost"
                  size="sm"
                  onClick={() => update(nic.key, { addresses: [...nic.addresses, newAddressDraft()] })}
                  disabled={nic.addresses.length >= MAX_ADDRESSES}
                  aria-label={`Add IP address to ${position}`}
                >
                  Add IP address
                </Button>
              </div>
            </li>
          )
        })}
      </ol>

      {errors.interfaces ? <p className={listStyles.error}>{errors.interfaces}</p> : null}

      <div>
        <Button variant="secondary" size="sm" onClick={() => onChange([...value, newInterfaceDraft()])} disabled={value.length >= MAX_INTERFACES}>
          Add interface
        </Button>
      </div>
    </fieldset>
  )
}
