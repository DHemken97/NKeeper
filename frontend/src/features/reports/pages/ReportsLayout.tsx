import { NavLink, Outlet, useLocation, useNavigate } from 'react-router'
import { useMediaQuery } from '../../../lib/mediaQuery'
import { useAuth } from '../../auth/context'
import { isAdministrator } from '../../auth/types'
import styles from './Reports.module.css'

/**
 * The reports NKeeper offers, in the section's list. Some reports are deliberately left out and are only
 * reached by their address: the insurance questionnaire, at /reports/insurance (the system administrator's alone).
 */
const REPORTS = [
  { path: 'inventory', label: 'Inventory', description: 'Host counts by tag, OS, service, username and more' },
  { path: 'ip-addresses', label: 'IP address map', description: 'Hosts by address, one column per /24 subnet' },
  { path: 'dependencies', label: 'Dependency map', description: 'What connects to what, from scans: hosts, services and ports' },
  { path: 'duplicates', label: 'Duplicate hosts', description: 'Hosts that look like the same machine: combine them' },
  { path: 'health', label: 'Health', description: 'What’s down, and certificates about to expire' },
  { path: 'vm-resources', label: 'VM hosts & resources', description: 'Each VM host’s CPU and memory, and what its VMs use' },
  { path: 'zabbix', label: 'Zabbix', description: 'Hosts in Zabbix and NKeeper: link them, or add Zabbix’s to NKeeper', adminOnly: true },
  { path: 'audit', label: 'Audit log', description: 'Sign-ins, sessions and changes, with recordings', adminOnly: true },
]

/** The Reports section: the list of reports, and the chosen one. */
export function ReportsLayout() {
  const { user } = useAuth()
  const admin = isAdministrator(user)
  const reports = REPORTS.filter((report) => admin || !report.adminOnly)
  const narrow = useMediaQuery('(max-width: 720px)')
  const current = useLocation().pathname.split('/')[2]
  const navigate = useNavigate()
  return (
    <div className={styles.page}>
      <nav className={styles.sidebar} aria-label="Reports">
        <h1 className={styles.title}>Reports</h1>
        {narrow ? (
          // The whole list would leave no room for the report.
          <select className={styles.reportSelect} aria-label="Report" value={current} onChange={(event) => void navigate(event.target.value)}>
            {/* A report that's only reached by its address. */}
            {reports.some((report) => report.path === current) ? null : <option value={current}>Choose a report</option>}
            {reports.map((report) => (
              <option key={report.path} value={report.path}>
                {report.label}
              </option>
            ))}
          </select>
        ) : (
          <ul className={styles.reportList}>
            {reports.map((report) => (
              <li key={report.path}>
                <NavLink to={report.path} className={({ isActive }) => `${styles.reportLink} ${isActive ? styles.reportLinkActive : ''}`}>
                  <span>{report.label}</span>
                  <span className={styles.reportDescription}>{report.description}</span>
                </NavLink>
              </li>
            ))}
          </ul>
        )}
      </nav>
      <section className={styles.report}>
        <Outlet />
      </section>
    </div>
  )
}
