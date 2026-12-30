const HOLD_MS = 500
const MOVE_TOLERANCE_PX = 10
/** Places where a long press already means something else: selecting text, link previews, remote screens. */
const LEFT_ALONE = 'input, textarea, select, [contenteditable], a[href], canvas, .xterm'

/** iPhones and iPads (which call themselves Macs) never send `contextmenu`; Android does. */
export function lacksLongPressMenu({ userAgent, maxTouchPoints }: Pick<Navigator, 'userAgent' | 'maxTouchPoints'> = navigator): boolean {
  return /iPhone|iPad|iPod/.test(userAgent) || (/Macintosh/.test(userAgent) && maxTouchPoints > 1)
}

/** Makes a long press open what a right-click does, on devices that don't do so themselves. Returns its undo. */
export function installLongPress(): () => void {
  let timer: number | undefined
  let start: { x: number; y: number } | null = null
  let opened = false

  const cancel = () => {
    window.clearTimeout(timer)
    start = null
  }
  const onStart = (event: TouchEvent) => {
    cancel()
    opened = false
    const target = event.target
    if (event.touches.length !== 1 || !(target instanceof Element) || target.closest(LEFT_ALONE)) {
      return
    }
    const { clientX, clientY } = event.touches[0]
    start = { x: clientX, y: clientY }
    timer = window.setTimeout(() => {
      // Handled (a menu opened) when its handler prevents the default.
      opened = !target.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX, clientY, button: 2 }))
    }, HOLD_MS)
  }
  const onMove = (event: TouchEvent) => {
    const touch = event.touches[0]
    if (start && Math.hypot(touch.clientX - start.x, touch.clientY - start.y) > MOVE_TOLERANCE_PX) {
      cancel()
    }
  }
  const onEnd = (event: TouchEvent) => {
    cancel()
    if (opened) {
      // Lifting the finger isn't also a tap on what was pressed.
      event.preventDefault()
    }
  }

  document.addEventListener('touchstart', onStart, { passive: true })
  document.addEventListener('touchmove', onMove, { passive: true })
  document.addEventListener('touchend', onEnd, { passive: false })
  document.addEventListener('touchcancel', cancel)
  return () => {
    cancel()
    document.removeEventListener('touchstart', onStart)
    document.removeEventListener('touchmove', onMove)
    document.removeEventListener('touchend', onEnd)
    document.removeEventListener('touchcancel', cancel)
  }
}
