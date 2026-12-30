import { useState } from 'react'
import { NavLink, Outlet, useLocation, useNavigate } from 'react-router'
import { ChangePasswordDialog } from '../../features/account/components/ChangePasswordDialog'
import { ColorSchemeDialog } from '../../features/appearance/components/ColorSchemeDialog'
import { useAuth } from '../../features/auth/context'
import { isAdministrator } from '../../features/auth/types'
import { WorkspacePage } from '../../features/inventory/pages/WorkspacePage'
import { useHotkeys } from '../../lib/hotkeys'
import { useMediaQuery } from '../../lib/mediaQuery'
import { Alert } from '../ui/Alert'
import { ContextMenu } from '../ui/ContextMenu'
import { Logo } from '../ui/Logo'
import styles from './AppLayout.module.css'
import { ShortcutsDialog } from './ShortcutsDialog'

/**
 * Shell for authenticated pages: a compact top bar, and the page filling the rest of the window.
 * Once opened, the Hosts workspace stays mounted and is only hidden on the other pages, so its
 * sessions keep running and it comes back as it was left.
 */
export function AppLayout() {
  const { user, logout } = useAuth()
  const [menu, setMenu] = useState<{ x: number; y: number } | null>(null)
  const [changingPassword, setChangingPassword] = useState(false)
  const [choosingColors, setChoosingColors] = useState(false)
  const [notice, setNotice] = useState<{ kind: 'error' | 'info'; text: string } | null>(null)
  const admin = isAdministrator(user)
  // A phone needs the room for the page links.
  const narrow = useMediaQuery('(max-width: 480px)')
  const navigate = useNavigate()
  const { pathname, search } = useLocation()
  const [showingShortcuts, setShowingShortcuts] = useState(false)
  const onHosts = pathname === '/'
  // Not opened until first needed, so other pages don't load the hosts. `search` is the view to go back to.
  const [workspace, setWorkspace] = useState({ opened: onHosts, search: onHosts ? search : '' })
  if (onHosts && (!workspace.opened || workspace.search !== search)) {
    setWorkspace({ opened: true, search })
  }
  const hostsLink = { pathname: '/', search: workspace.search }

  useHotkeys([
    { keys: ['?', 'Ctrl+/'], run: () => setShowingShortcuts(true) },
    // On the Hosts page itself, the workspace takes Alt+Shift+H to the tree, keeping the view.
    { keys: 'Alt+Shift+H', run: () => navigate(hostsLink), enabled: !onHosts },
    { keys: 'Alt+Shift+R', run: () => navigate('/reports') },
    { keys: 'Alt+Shift+U', run: () => navigate('/users'), enabled: admin },
    { keys: 'Alt+Shift+S', run: () => navigate('/settings'), enabled: admin },
  ])

  async function handleSignOut() {
    setNotice(null)
    try {
      await logout()
    } catch {
      setNotice({ kind: 'error', text: 'Sign-out failed. Check your connection and try again.' })
    }
  }

  return (
    <div className={styles.shell}>
      <header className={styles.header}>
        <Logo size={24} showName={!narrow} />
        <nav className={styles.nav} aria-label="Main">
          <NavLink to={hostsLink} end className={({ isActive }) => `${styles.navLink} ${isActive ? styles.navLinkActive : ''}`}>
            Hosts
          </NavLink>
          <NavLink to="/reports" className={({ isActive }) => `${styles.navLink} ${isActive ? styles.navLinkActive : ''}`}>
            Reports
          </NavLink>
          {admin ? (
            <NavLink to="/users" className={({ isActive }) => `${styles.navLink} ${isActive ? styles.navLinkActive : ''}`}>
              Users
            </NavLink>
          ) : null}
          {admin ? (
            <NavLink to="/settings" className={({ isActive }) => `${styles.navLink} ${isActive ? styles.navLinkActive : ''}`}>
              Settings
            </NavLink>
          ) : null}
        </nav>
        <button
          type="button"
          className={styles.accountButton}
          aria-haspopup="menu"
          aria-expanded={menu !== null}
          title={user?.email ?? undefined}
          onClick={(event) => {
            const rect = event.currentTarget.getBoundingClientRect()
            setMenu({ x: rect.right - 200, y: rect.bottom + 4 })
          }}
        >
          <span className={styles.avatar} aria-hidden="true">
            {user?.userName.slice(0, 1).toUpperCase()}
          </span>
          <span className={styles.user}>{user?.userName}</span>
          <svg viewBox="0 0 12 12" width="12" height="12" aria-hidden="true">
            <path d="M2.5 4.5 6 8l3.5-3.5" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
          </svg>
        </button>
      </header>
      {notice ? (
        <div className={styles.banner}>
          <Alert variant={notice.kind}>{notice.text}</Alert>
        </div>
      ) : null}
      <main className={styles.content}>
        {workspace.opened ? <WorkspacePage visible={onHosts} /> : null}
        <Outlet />
      </main>

      {menu ? (
        <ContextMenu
          label="Account"
          x={menu.x}
          y={menu.y}
          onClose={() => setMenu(null)}
          entries={[
            { kind: 'header', label: user?.email ?? user?.userName ?? '' },
            // A domain account's password is changed in Windows; single sign-on accounts have none.
            ...(user?.isDirectoryAccount || user?.isSingleSignOnAccount ? [] : [{ kind: 'item', label: 'Change password', onSelect: () => setChangingPassword(true) } as const]),
            ...(admin ? [{ kind: 'item', label: 'Move to a new server…', onSelect: () => navigate('/transfer') } as const] : []),
            { kind: 'item', label: 'Color scheme', onSelect: () => setChoosingColors(true) },
            { kind: 'item', label: 'Keyboard shortcuts', shortcut: '?', onSelect: () => setShowingShortcuts(true) },
            { kind: 'separator' },
            { kind: 'item', label: 'Sign out', onSelect: () => void handleSignOut() },
          ]}
        />
      ) : null}
      {choosingColors ? <ColorSchemeDialog onClose={() => setChoosingColors(false)} /> : null}
      {showingShortcuts ? <ShortcutsDialog onClose={() => setShowingShortcuts(false)} /> : null}
      {changingPassword ? (
        <ChangePasswordDialog
          onClose={() => setChangingPassword(false)}
          onChanged={() => {
            setChangingPassword(false)
            setNotice({ kind: 'info', text: 'Your password was changed. Other sessions were signed out.' })
          }}
        />
      ) : null}
    </div>
  )
}
