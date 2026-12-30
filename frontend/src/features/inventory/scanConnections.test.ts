import { describe, expect, it } from 'vitest'
import { HTTP1_SCANS, scanPoolSizes } from './scanConnections'

describe('how many scans run at once', () => {
  const [ssh, rdp, none] = [{ waiting: 100, atOnce: 32 }, { waiting: 20, atOnce: 16 }, { waiting: 0, atOnce: 16 }]

  it('is what Settings says when requests share a connection', () => {
    expect(scanPoolSizes(ssh, rdp, true)).toEqual({ others: 32, rdp: 16 })
    expect(scanPoolSizes({ waiting: 2, atOnce: 32 }, none, true)).toEqual({ others: 2, rdp: 0 })
  })

  it('leaves the browser connections for the rest of NKeeper otherwise', () => {
    expect(scanPoolSizes(ssh, none, false)).toEqual({ others: HTTP1_SCANS, rdp: 0 })
    expect(scanPoolSizes(none, rdp, false)).toEqual({ others: 0, rdp: HTTP1_SCANS })
    expect(scanPoolSizes(ssh, rdp, false)).toEqual({ others: HTTP1_SCANS - 1, rdp: 1 })
  })
})
