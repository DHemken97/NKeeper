import { effectiveTags } from './inheritance'
import { formatAccount, PROTOCOL_INFO, type Host } from './types'

/** A host field a search term can be limited to, e.g. `hostname:web` or `ip:10.0.1.`. */
export type SearchField = 'name' | 'hostname' | 'ip' | 'mac' | 'description' | 'serial' | 'tag' | 'service' | 'port' | 'login'

export type SearchTerm =
  | { kind: 'text'; text: string }
  | { kind: 'tag'; name: string; value: string }
  | { kind: 'field'; field: SearchField; text: string }

/** The names a field can be written as (any case). Any other `name:value` is a tag. */
const FIELDS: Record<string, SearchField> = {
  name: 'name',
  hostname: 'hostname',
  ip: 'ip',
  mac: 'mac',
  description: 'description',
  desc: 'description',
  serial: 'serial',
  tag: 'tag',
  tags: 'tag',
  service: 'service',
  services: 'service',
  port: 'port',
  login: 'login',
  user: 'login',
  username: 'login',
}

// name:"quoted value" | name:value | "quoted text" | word
const TOKEN = /([^\s:"]+):"([^"]*)"?|([^\s:"]+):(\S*)|"([^"]*)"?|(\S+)/g

/**
 * Parses a search box query. Every term must match (AND), whatever the case:
 * - `sql prod` / `-kvma` — free text, matched against names, addresses, descriptions, tags, services and accounts
 * - `hostname:-kvma` / `ip:10.0.1.` / `tag:ofs` — the text in that field only (see {@link FIELDS});
 *   repeat a field to require each, e.g. `tag:ofs tag:kvm`
 * - `env:production` / `site:"Datacenter A"` — any other name: a tag with that name whose value contains the text
 * - `env:` / `hostname:` — any host that has an `env` tag, or a hostname
 *
 * Tags include the ones a VM inherits from the host it runs on.
 */
export function parseSearch(query: string): SearchTerm[] {
  const terms: SearchTerm[] = []
  for (const match of query.matchAll(TOKEN)) {
    const [, quotedName, quotedValue, name, value, quotedText, word] = match
    if (quotedName !== undefined || name !== undefined) {
      const key = (quotedName ?? name).toLowerCase()
      const text = (quotedName !== undefined ? quotedValue.trim() : value).toLowerCase()
      const field = Object.hasOwn(FIELDS, key) ? FIELDS[key] : undefined
      terms.push(field ? { kind: 'field', field, text } : { kind: 'tag', name: key, value: text })
    } else {
      const text = (quotedText ?? word ?? '').trim().toLowerCase()
      if (text) {
        terms.push({ kind: 'text', text })
      }
    }
  }
  return terms
}

/** A service's port: its own, else its protocol's usual one (an SSH service with no port is on 22). */
const servicePort = (s: Host['services'][number]) => (s.port ?? PROTOCOL_INFO[s.protocol].defaultPort)?.toString()

/** The values a field term is matched against. */
function fieldValues(host: Host, field: SearchField): (string | null | undefined)[] {
  switch (field) {
    case 'name':
      return [host.name]
    case 'hostname':
      return [host.hostname]
    case 'ip':
      return [host.ipAddress]
    case 'mac':
      return [host.macAddress]
    case 'description':
      return [host.description]
    case 'serial':
      return [host.serialNumber]
    case 'tag':
      // The name, the value, or both as written: `tag:site`, `tag:dc-a`, `tag:site:dc-a`.
      return effectiveTags(host).flatMap((t) => [t.name, t.value, `${t.name}:${t.value ?? ''}`, `${t.name}: ${t.value ?? ''}`])
    case 'service':
      return host.services.flatMap((s) => [PROTOCOL_INFO[s.protocol].label, s.protocol, s.label, servicePort(s), s.address, s.instance])
    case 'port':
      return host.services.map(servicePort)
    case 'login':
      return host.credentials.flatMap((c) => [c.label, formatAccount(c)])
  }
}

/** Letters and digits only, so `mac:aabbcc` finds `AA:BB:CC:…` and `mac:aa-bb` finds it too. */
const macDigits = (value: string) => value.toLowerCase().replace(/[^0-9a-f]/g, '')

function matchesField(host: Host, field: SearchField, text: string): boolean {
  const values = fieldValues(host, field).filter((v): v is string => !!v)
  if (text === '') {
    // `hostname:` — has one at all.
    return values.length > 0
  }
  if (field === 'port' && /^\d+$/.test(text)) {
    // A port is a number: port:22 isn't 2222.
    return values.includes(text)
  }
  if (field === 'mac' && macDigits(text) !== '') {
    return values.some((v) => macDigits(v).includes(macDigits(text)))
  }
  return values.some((v) => v.toLowerCase().includes(text))
}

function searchableText(host: Host): string {
  return [
    host.name,
    host.hostname,
    host.ipAddress,
    host.macAddress,
    host.description,
    ...effectiveTags(host).flatMap((t) => [t.name, t.value]),
    ...host.services.flatMap((s) => [PROTOCOL_INFO[s.protocol].label, s.label, s.port?.toString(), s.address, s.instance]),
    ...host.credentials.flatMap((c) => [c.label, formatAccount(c)]),
  ]
    .filter(Boolean)
    .join('\n')
    .toLowerCase()
}

export function matchesSearch(host: Host, terms: SearchTerm[]): boolean {
  if (terms.length === 0) {
    return true
  }
  const text = searchableText(host)
  return terms.every((term) => {
    switch (term.kind) {
      case 'text':
        return text.includes(term.text)
      case 'field':
        return matchesField(host, term.field, term.text)
      case 'tag':
        return effectiveTags(host).some((tag) => tag.name.toLowerCase() === term.name && (tag.value ?? '').toLowerCase().includes(term.value))
    }
  })
}

/**
 * A search term that selects one tag, quoting the value when needed. A tag named like a field
 * (a tag called `ip`, say) is written as `tag:"ip: value"`, since `ip:value` searches the IP address.
 */
export function tagSearchTerm(name: string, value: string | null): string {
  const v = value ?? ''
  if (Object.hasOwn(FIELDS, name.toLowerCase())) {
    return `tag:"${`${name}: ${v.replace(/"/g, '')}`.trimEnd()}"`
  }
  return /[\s"]/.test(v) ? `${name}:"${v.replace(/"/g, '')}"` : `${name}:${v}`
}
