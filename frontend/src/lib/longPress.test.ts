import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { installLongPress, lacksLongPressMenu } from './longPress'

function touch(type: string, target: Element, x = 20, y = 30) {
  const event = new Event(type, { bubbles: true, cancelable: true })
  Object.assign(event, { touches: type === 'touchend' ? [] : [{ clientX: x, clientY: y }] })
  target.dispatchEvent(event)
  return event
}

describe('long press', () => {
  let undo: () => void
  const onMenu = vi.fn((event: MouseEvent) => event.preventDefault())

  beforeEach(() => {
    vi.useFakeTimers()
    document.body.innerHTML = '<button>web01</button><input>'
    document.body.addEventListener('contextmenu', onMenu)
    onMenu.mockClear()
    undo = installLongPress()
  })
  afterEach(() => {
    undo()
    document.body.removeEventListener('contextmenu', onMenu)
    vi.useRealTimers()
  })
  const button = () => document.querySelector('button')!

  it('opens the menu where the finger is, and lifting it is not a tap', () => {
    touch('touchstart', button())
    vi.advanceTimersByTime(600)
    expect(onMenu.mock.calls[0][0]).toMatchObject({ clientX: 20, clientY: 30, target: button() })
    expect(touch('touchend', button()).defaultPrevented).toBe(true)
  })

  it('leaves taps, scrolling and text boxes alone', () => {
    touch('touchstart', button())
    expect(touch('touchend', button()).defaultPrevented).toBe(false)
    vi.advanceTimersByTime(600)

    touch('touchstart', button())
    touch('touchmove', button(), 20, 60)
    vi.advanceTimersByTime(600)

    touch('touchstart', document.querySelector('input')!)
    vi.advanceTimersByTime(600)
    expect(onMenu).not.toHaveBeenCalled()
  })

  it('is only for iPhones and iPads: other devices open menus themselves', () => {
    expect(lacksLongPressMenu({ userAgent: 'Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X)', maxTouchPoints: 5 })).toBe(true)
    expect(lacksLongPressMenu({ userAgent: 'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7)', maxTouchPoints: 5 })).toBe(true)
    expect(lacksLongPressMenu({ userAgent: 'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7)', maxTouchPoints: 0 })).toBe(false)
    expect(lacksLongPressMenu({ userAgent: 'Mozilla/5.0 (Linux; Android 15; Pixel 9)', maxTouchPoints: 5 })).toBe(false)
  })
})
