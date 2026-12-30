import { act, fireEvent, render, screen } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { PHONE } from '../../lib/mediaQuery'
import { mockMedia } from '../../test/media'
import { ContextMenu, type MenuEntry } from './ContextMenu'

const onClose = vi.fn()
const onScan = vi.fn()

const entries: MenuEntry[] = [
  { kind: 'header', label: 'web01' },
  { kind: 'item', label: 'Edit', onSelect: vi.fn() },
  { kind: 'item', label: 'Tasks', submenu: [{ kind: 'item', label: 'Scan', onSelect: onScan }] },
]

const open = () => render(<ContextMenu label="Actions for web01" entries={entries} x={10} y={10} onClose={onClose} />)
const item = (name: string) => screen.getByRole('menuitem', { name })
/** Long enough for a tap to count: whatever appeared under the finger has settled. */
const settle = () => act(() => vi.advanceTimersByTime(400))

beforeEach(() => {
  vi.useFakeTimers()
  onClose.mockReset()
  onScan.mockReset()
  return () => vi.useRealTimers()
})

describe('context menu on a phone', () => {
  beforeEach(() => mockMedia((query) => query === PHONE))

  it('shows one level at a time, with a way back', () => {
    open()
    expect(screen.getByText('web01')).toBeInTheDocument()
    settle()
    fireEvent.click(item('Tasks'))

    expect(screen.getByRole('menu', { name: 'Tasks' })).toBeInTheDocument()
    expect(screen.queryByRole('menu', { name: 'Actions for web01' })).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Back' }))
    expect(screen.getByRole('menu', { name: 'Actions for web01' })).toBeInTheDocument()
    expect(item('Tasks')).toHaveFocus()

    fireEvent.click(item('Tasks'))
    settle()
    fireEvent.click(item('Scan'))
    expect(onScan).toHaveBeenCalledOnce()
    expect(onClose).toHaveBeenCalledOnce()
  })

  it('ignores a second tap on what has just appeared under the finger', () => {
    open()
    settle()
    fireEvent.click(item('Tasks'))
    fireEvent.click(item('Scan'))
    expect(onScan).not.toHaveBeenCalled()

    settle()
    fireEvent.click(item('Scan'))
    expect(onScan).toHaveBeenCalledOnce()
  })

  it('closes on a tap outside, but not when the screen resizes as the keyboard closes', () => {
    open()
    fireEvent(window, new Event('resize'))
    const backdrop = screen.getByRole('menu').parentElement!.parentElement!
    // The finger whose long press opened it, lifting.
    fireEvent.click(backdrop)
    expect(onClose).not.toHaveBeenCalled()

    settle()
    fireEvent.click(backdrop)
    expect(onClose).toHaveBeenCalledOnce()
  })
})

describe('context menu beside the pointer', () => {
  it('opens a submenu under a mouse, but not as a finger lands on its item', () => {
    open()
    fireEvent(item('Tasks'), new PointerEvent('pointerover', { bubbles: true, pointerType: 'touch' }))
    expect(screen.queryByRole('menu', { name: 'Tasks' })).not.toBeInTheDocument()
    fireEvent.click(item('Tasks'))
    expect(screen.getByRole('menu', { name: 'Tasks' })).toBeInTheDocument()

    fireEvent(item('Edit'), new PointerEvent('pointerover', { bubbles: true, pointerType: 'mouse' }))
    expect(screen.queryByRole('menu', { name: 'Tasks' })).not.toBeInTheDocument()
    fireEvent(item('Tasks'), new PointerEvent('pointerover', { bubbles: true, pointerType: 'mouse' }))
    expect(screen.getByRole('menu', { name: 'Tasks' })).toBeInTheDocument()
  })

  it('stays open while it is scrolled itself, and closes when the page is', () => {
    open()
    fireEvent.scroll(screen.getByRole('menu'))
    expect(onClose).not.toHaveBeenCalled()
    fireEvent.scroll(document)
    expect(onClose).toHaveBeenCalled()
  })
})
