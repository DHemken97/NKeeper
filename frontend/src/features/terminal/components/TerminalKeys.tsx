import type { PointerEvent } from 'react'
import styles from './Session.module.css'

const KEYS = [
  { label: 'Esc', data: '\x1b' },
  { label: 'Tab', data: '\t' },
] as const

const ARROWS = [
  { label: '←', name: 'Left', code: 'D' },
  { label: '↑', name: 'Up', code: 'A' },
  { label: '↓', name: 'Down', code: 'B' },
  { label: '→', name: 'Right', code: 'C' },
] as const

interface TerminalKeysProps {
  /** Ctrl is held for the next key typed. */
  ctrl: boolean
  onCtrl: () => void
  /** Sends a key's data to the session. */
  onKey: (data: string) => void
  /** Sends an arrow key, by the last letter of its escape sequence. */
  onArrow: (code: string) => void
}

/** The keys a phone's on-screen keyboard lacks, in a row under the terminal. */
export function TerminalKeys({ ctrl, onCtrl, onKey, onArrow }: TerminalKeysProps) {
  // Taking focus from the terminal would close the on-screen keyboard.
  const keepFocus = (event: PointerEvent) => event.preventDefault()
  return (
    <div className={styles.keys} role="toolbar" aria-label="Terminal keys" onPointerDown={keepFocus} onMouseDown={(event) => event.preventDefault()}>
      {KEYS.map((key) => (
        <button key={key.label} type="button" onClick={() => onKey(key.data)}>
          {key.label}
        </button>
      ))}
      <button type="button" aria-pressed={ctrl} onClick={onCtrl}>
        Ctrl
      </button>
      {ARROWS.map((arrow) => (
        <button key={arrow.code} type="button" aria-label={arrow.name} onClick={() => onArrow(arrow.code)}>
          {arrow.label}
        </button>
      ))}
    </div>
  )
}
