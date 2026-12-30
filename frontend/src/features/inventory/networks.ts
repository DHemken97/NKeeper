/** A network in CIDR form, e.g. 10.0.0.0/8: its address as a number, and how many leading bits count. */
export interface Network {
  bits: 32 | 128
  base: bigint
  prefix: number
}

function parseIpv4(text: string): bigint | null {
  const parts = text.split('.')
  if (parts.length !== 4 || parts.some((p) => !/^\d{1,3}$/.test(p) || Number(p) > 255)) {
    return null
  }
  return parts.reduce((value, p) => (value << 8n) | BigInt(p), 0n)
}

function parseIpv6(text: string): bigint | null {
  if (!/^[0-9a-f:.]+$/i.test(text) || text.split('::').length > 2) {
    return null
  }
  // An IPv4 address at the end (::ffff:10.0.0.1) is its last two groups.
  let groups = text
  const lastColon = text.lastIndexOf(':')
  if (text.slice(lastColon + 1).includes('.')) {
    const v4 = parseIpv4(text.slice(lastColon + 1))
    if (v4 === null) {
      return null
    }
    groups = `${text.slice(0, lastColon + 1)}${(v4 >> 16n).toString(16)}:${(v4 & 0xffffn).toString(16)}`
  }
  const [head, tail] = groups.split('::')
  const split = (part: string | undefined) => (part ? part.split(':') : [])
  const [before, after] = [split(head), split(tail)]
  const missing = 8 - before.length - after.length
  if ((tail === undefined ? missing !== 0 : missing < 1) || [...before, ...after].some((g) => !/^[0-9a-f]{1,4}$/i.test(g))) {
    return null
  }
  return [...before, ...Array<string>(tail === undefined ? 0 : missing).fill('0'), ...after].reduce((value, g) => (value << 16n) | BigInt(`0x${g}`), 0n)
}

/** An address as a number, and whether it's IPv4 (32 bits) or IPv6 (128); IPv4-mapped IPv6 is IPv4. */
function parseAddress(text: string): { bits: 32 | 128; value: bigint } | null {
  const v4 = parseIpv4(text)
  if (v4 !== null) {
    return { bits: 32, value: v4 }
  }
  const v6 = text.includes(':') ? parseIpv6(text) : null
  if (v6 === null) {
    return null
  }
  return v6 >> 32n === 0xffffn ? { bits: 32, value: v6 & 0xffffffffn } : { bits: 128, value: v6 }
}

/**
 * Networks typed as CIDR ranges (or single addresses) separated by commas, spaces or new lines, e.g.
 * "10.0.0.0/8, 192.168.0.0/16". Entries that aren't networks come back in `invalid`.
 */
export function parseNetworks(text: string): { networks: Network[]; invalid: string[] } {
  const networks: Network[] = []
  const invalid: string[] = []
  for (const entry of text.split(/[\s,;]+/).filter(Boolean)) {
    const [addressText, prefixText, ...rest] = entry.split('/')
    const address = parseAddress(addressText)
    const prefix = prefixText === undefined ? address?.bits : /^\d{1,3}$/.test(prefixText) ? Number(prefixText) : NaN
    if (!address || rest.length > 0 || prefix === undefined || !(prefix >= 0 && prefix <= address.bits)) {
      invalid.push(entry)
      continue
    }
    networks.push({ bits: address.bits, base: address.value, prefix })
  }
  return { networks, invalid }
}

/** Whether an address is in one of the networks: always, when there are none. */
export function inNetworks(networks: readonly Network[], address: string): boolean {
  if (networks.length === 0) {
    return true
  }
  const parsed = parseAddress(address)
  if (!parsed) {
    return false
  }
  return networks.some((n) => {
    const shift = BigInt(n.bits - n.prefix)
    return n.bits === parsed.bits && parsed.value >> shift === n.base >> shift
  })
}

/** "10.1.2.0/24" for an IPv4 address; null otherwise. */
export function subnetOf(address: string | null): string | null {
  const match = address?.match(/^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.\d{1,3}$/)
  return match ? `${match[1]}.${match[2]}.${match[3]}.0/24` : null
}
