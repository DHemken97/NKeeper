# Security

NKeeper holds credentials for the machines it connects to, so it's built to keep them on the server, verify every server it talks to, and limit what each user can reach. It hasn't had an independent security review yet.

- [Accounts and sign-in](#accounts-and-sign-in)
- [Stored secrets](#stored-secrets)
- [Access control](#access-control)
- [Remote sessions](#remote-sessions)
- [Web sessions](#web-sessions)
- [The browser side](#the-browser-side)
- [Deployment](#deployment)
- [If someone gets root](#if-someone-gets-root)
- [Known gaps](#known-gaps)

## Accounts and sign-in

- **Passwords** are hashed by ASP.NET Core Identity (PBKDF2). They need at least 12 characters, with upper case, lower case and a digit. Plain-text passwords are never stored or logged.
- **Generic errors.** A wrong password, an unknown user and a locked-out account all get the same `401`. Unknown users still cost a password-hash computation, so response timing doesn't reveal which accounts exist.
- **Brute-force protection:** sign-in attempts are rate-limited per IP (`429` with `Retry-After`), and accounts are locked for 15 minutes after 5 failures.
- **Server-side sessions.** The cookie is `HttpOnly`, `SameSite=Strict` and `Secure` (outside development), and holds only an encrypted session key. The session itself is a database row, so signing out deletes it and a copied cookie stops working immediately. Nothing authentication-related is kept in `localStorage` or `sessionStorage`.
- **Accounts are re-checked on every request.** Disabling a user, changing their role or resetting their password takes effect at once. It signs them out everywhere and ends their open sessions.
- **No public sign-up.** The first administrator comes from a guarded, create-only bootstrap step, and the setup scripts remove its password from the configuration afterwards.
- **Active Directory sign-in** (optional) binds to a domain controller as the user over LDAPS or StartTLS. Clear-text LDAP is refused unless explicitly allowed. Empty passwords are rejected, so an unauthenticated bind never counts as a sign-in. A domain account can never take over a local account of the same name.
- **Single sign-on** (optional) uses the OpenID Connect authorization code flow with PKCE. The `state`, nonce and token signature are checked against the configured issuer by ASP.NET Core's handler, and the correlation cookie ties the answer to the browser that started the sign-in, so a forged or replayed callback fails. The provider's answer never becomes a session by itself: it is mapped to an NKeeper account by the provider's subject id only. A name or email that already belongs to another account is refused, never linked, so renaming yourself at the provider can't take over an account. Single sign-on accounts have no password, so password guesses against them can't sign in or lock them out. Return addresses after sign-in are limited to paths within NKeeper.
- **Emailed sign-in codes** (optional, per user). After the first step, NKeeper emails a random 9-digit code (from a cryptographic random generator) and grants no access until it's entered. The pending sign-in is a database row that the browser points at with a random 256-bit token in an `HttpOnly`, `SameSite=Strict` cookie. Only a hash of the token and an HMAC of the code are stored. Codes expire after 10 minutes, five wrong codes cancel the sign-in, resends are limited, and the endpoints share the sign-in rate limit. A domain password kept for RDP pass-through waits encrypted with the pending sign-in, and moves to the session only once the code is right. The code is only as safe as the user's mailbox.
- **SMTP credentials** are encrypted with Data Protection like host credentials, are write-only through the API, and the settings are administrators-only.

- **Audit trail.** Sign-ins (failed ones by the name tried, never the password), sessions and changes are recorded in the database by a separate connection, so a failed or rolled-back change can't remove its record, and recording never breaks the action. Only administrators can read it. Terminal recordings keep output only, never keystrokes. The trail is append-only through NKeeper, but a database administrator can still change it: it isn't tamper-proof against someone with direct database access.

## Stored secrets

- **Write-only encryption.** Credential passwords and private keys are encrypted with ASP.NET Core Data Protection before they reach the database. The API never returns them: responses only say `hasPassword` / `hasPrivateKey`.
- **Integration secrets** (the SMTP password and the Zabbix API token) are encrypted the same way and never returned: responses only say whether one is saved. The Zabbix server's certificate is pinned when it isn't publicly valid, as for web sessions.
- **Domain sign-in passwords** (when RDP pass-through is on) are encrypted the same way and stored on the user's server-side session row, never in the cookie or the browser. Signing out, expiry and revocation delete them with the session. They are used only for RDP sessions the user opens with **My sign-in**.
- **Server-side use only.** Secrets are decrypted in memory at the moment of connecting. **Cloning** a host copies the encrypted values on the server, so they never reach the browser either.
- **Key storage.** The Data Protection keys are stored in PostgreSQL, so restarts keep working.
  - **Native Linux:** each key is encrypted with a certificate before it's stored: RSA-3072, generated by the setup script as `/etc/nkeeper/data-protection.pem`, owned by root and readable only by the `nkeeper` service user. The API loads it at start-up and decrypts the keys in memory. A copy of the database (a dump, a backup, or another database login) can't decrypt the stored secrets without that file.
  - **Upgrades:** keys stored before the certificate existed are encrypted at the first start with it, and the table is rewritten so the unencrypted versions don't linger in its files. Older backups still hold them unencrypted.
  - **Wrong or missing certificate:** if the stored keys need a certificate that isn't configured, or a different one, NKeeper refuses to start instead of making new keys and leaving the stored secrets unreadable.
  - **Docker and IIS:** the keys are **not** encrypted (`DataProtection__CertificatePath` isn't set), so the database and its backups are as sensitive as the passwords (see [Known gaps](#known-gaps)).
- **Moving to a new server.** The export file contains every stored password in plain text, inside an encryption layer:
  - **Encryption:** AES-256-GCM in 64 KB chunks, under a key derived from the passphrase (PBKDF2-HMAC-SHA512, 600,000 iterations, random salt).
  - **Integrity:** the header (version, salt, settings) is authenticated with every chunk. Each chunk's nonce encodes its position and whether it's the last one, so any change, reordering, truncation or addition is refused before anything is imported. Weak key-derivation settings in a file are refused too.
  - **Passphrase:** generated with 148 bits by default, at least 16 characters if chosen. It is never stored or logged.
  - **What isn't included:** the old server's Data Protection keys and sign-in sessions. The new server re-encrypts the secrets with its own keys.
  - **Who can export:** administrators, and only after re-entering their password (this counts toward lockout). Imports are accepted only by an *empty* instance, whose only account is the administrator importing, so an import can't overwrite a live inventory. Both are rate limited and logged.
  - **The file is only as safe as the passphrase:** keep them apart, and delete the file after the move.
- **Configuration files** with secrets are readable only by their owners:
  - Docker: `.env`;
  - native Linux: `/etc/nkeeper/nkeeper.env`;
  - IIS: `web.config` and `state.json`.

## Access control

- **Authenticated by default.** Every endpoint requires an authenticated user unless it explicitly opts out (sign-in, health checks).
- **Administrators and users.** Users reach only hosts granted to them (by tag group or individually) at *Use* or *Manage* level. Hosts they can't see answer `404`; hosts they can't manage answer `403` to changes.
- **Sessions go through the same checks.** Every kind of session resolves its host, service and credential through those rules. A credential can only be used with its own host, and a session request can't name another host's credential.
- **Changes are logged** with the administrator who made them.

## Remote sessions

- **The server connects.** Browsers talk only to NKeeper. SSH, RDP, VNC, web and console connections are made by the server.
- **One-off logins** are sent in the first WebSocket message, never in a URL, and are never stored.
- **Trust on first use, then pinning.** SSH host keys, RDP certificates and self-signed HTTPS certificates must be confirmed by the user the first time. A changed key or certificate is refused, not prompted. RDP certificates are probed by the API, and the fingerprint is then pinned in guacd. RDP never falls back to legacy security without TLS. SQL Server connections are always encrypted (`Encrypt=Mandatory`) and pinned to the certificate the user trusted; the one exception to refusing a change is SQL Server's own *SSL_Self_Signed_Fallback* certificate, which the server makes anew at every start: a change from one of those to another asks the user again (saying why) and replaces the trusted one. Anyone able to intercept the connection could present such a certificate too, so give SQL Servers a real certificate where that matters.
- **guacd** (RDP/VNC) has no authentication of its own, so it's never published. It's reachable only on the Compose network or `127.0.0.1`, runs with all capabilities dropped, and receives only instructions that pass NKeeper's allow-list filter. Clipboard data is capped. Downloads, the user's own drives, printing, microphone and recording are disabled.
- **Files uploaded to RDP sessions** go through the API, not guacd's protocol. Each session has its own folder with a random name, which only the user who opened the session can upload to. guacd presents it to the remote computer as a drive and has read-only access to it, so the remote computer can't write to the NKeeper server. The folder is deleted when the session ends; any left by a crash are deleted when the API next starts. Until then the files are on the server's disk, unencrypted.
- **VNC** has no transport security. The session says "Unencrypted to host".
- **Jump hosts** are SSH servers the API tunnels through. Their host key must already be trusted, and the target's own host key or certificate is still verified end to end, so a jump host can't impersonate the hosts behind it. Users need access to both the host and its jump host.
- **Files (SFTP)** go through the API: uploads and downloads stream through it, never directly between browser and host. Downloads use one-time links that expire after a minute and work only for the user who asked. A folder download is zipped into a temp file on the NKeeper server, readable only by its service account and deleted when the response ends, so its contents are on that server's disk for that time. Every file operation is audited.
- **KVM consoles** are tunnelled through the SSH connection to the hypervisor (with its host key verified). Proxmox consoles opened through the Proxmox API use Proxmox's own one-time console ticket, over HTTPS to the node with its certificate verified. Over SSH on Proxmox, each console gets a new random VNC password, which Proxmox accepts for 30 seconds. It's passed on standard input, so it never shows in the node's process list. Each console belongs to the user who opened it, and closes when idle or after 12 hours.
- **SQL Server sessions** sign in with SQL logins only, from the API, with the login's password decrypted there and kept in the API's memory while the tab is open (each query window has its own connection). A session belongs to the user who opened it, ends with its tab or the browser page, and is closed 3 minutes after the browser last checked in, even mid-query. Explorer and script requests pass names as parameters or bracket-quoted identifiers, never as text pasted into SQL. Killing a session is audited; queries themselves are not.
- **Oracle, SAP ASE and Replication Server sessions** work the same way: a login with a password, decrypted in the API and kept in its memory while the tab is open; a session belongs to its user and closes with the tab or 3 minutes after the last check-in. How each is protected on the wire differs:
  - **Oracle:** native network encryption and integrity checking are *requested*. A server that doesn't offer them is still connected to, unencrypted. Require them on the server (`SQLNET.ENCRYPTION_SERVER = required`, `SQLNET.CRYPTO_CHECKSUM_SERVER = required`). There's no certificate to pin.
  - **SAP ASE and Replication Server:** the password is sent encrypted (`EncryptPassword`), but the rest of the session isn't, since NKeeper doesn't use ASE's SSL. Reach these servers over a network you trust, or through a jump host.
  - **What's audited and what isn't:** killing a session (Oracle `ALTER SYSTEM KILL SESSION`, ASE `kill`), resuming a Replication Server connection, and every Copy Database step (with what it ran) are audited. Management reports only read. The scripts they offer are never run by NKeeper, only opened for the user to run.
  - **Names and paths:** in reports and Copy Database, names and paths are checked before they reach SQL (database names as ASE accepts them, dump paths without quotes, a remote Backup Server the source already knows) and quoted. The create step runs only a `CREATE DATABASE … FOR LOAD` of the target.
- **WebSocket hijacking:** browsers attach cookies to cross-site WebSocket handshakes and CORS doesn't apply to them. So session endpoints only accept handshakes whose `Origin` is NKeeper itself (or a configured `Cors:AllowedOrigins` entry).
- **No orphaned connections:** a session's connection to the host closes with its tab, with the browser page, or (if the browser vanishes) once the server stops hearing from it: WebSockets are pinged every 30 seconds and dropped after 30 more without an answer; web and database sessions expire 3 minutes after the last check-in.
- **Limits and logging:** each user has session limits. Every session is logged with user, host, credential ID and duration, never secrets.

## Web sessions

Proxying a device's web interface means running someone else's web app, so each session is isolated:

- **Its own origin.** It runs on `nkw-<32 random hex>.<web domain>`, separate from NKeeper's, so its scripts can't read NKeeper's cookies or call NKeeper's API. NKeeper's API is never served on session origins, and NKeeper's cookies are never forwarded to the host.
- **A sandboxed frame** without `allow-top-navigation`, so the app can't navigate NKeeper away. Its framing rules are replaced with "only NKeeper may frame this".
- **A one-time launch link** sets a session cookie in that browser only. The session ends when its tab closes, when idle, at its maximum lifetime, or as soon as the user loses access.
- **A separate registrable domain** (`WebProxy:BaseDomain`, e.g. `nkeeper-web.example.net`) is recommended, so proxied apps can't even set cookies for NKeeper's parent domain.

## The browser side

- **CSRF:**
  - every non-GET request needs an antiforgery token (`X-XSRF-TOKEN`), bound to the user and checked against an `HttpOnly` cookie;
  - with `SameSite=Strict` cookies, that also covers sign-in CSRF.
- **Content Security Policy:**
  - scripts are allowed only from NKeeper itself, and NKeeper can't be framed;
  - inline styles are allowed, because the terminal injects them;
  - frames are allowed for web sessions.
  - nginx sets the policy, or the API sets it under IIS. Also sent: `X-Content-Type-Options`, `Referrer-Policy` and `Permissions-Policy`.
- **CORS** is off unless origins are listed explicitly.
- **Errors** are RFC 7807 problem details with a trace ID. Stack traces are never returned outside development.
- **Scans** need *Manage* access to the host. An internal scan is one SSH login, with the host key verified like any SSH session, running read-only commands. An external scan probes about 35 well-known TCP ports, plus the host's own service ports, on that host's saved address only. At most four external scans run at once. Neither saves anything: findings are applied by the user as a normal host edit.
- **Network scans** sweep a whole IPv4 subnet (a /20 at most) and are for administrators only. The dialog warns that they are loud and may set off firewalls, honeypots and intrusion detection, and the API refuses a scan unless that warning was acknowledged. Every scan is audited with its subnet. Only one runs at a time, each probe is short, and connections are capped (256 at once). The probes only read what services volunteer — pings, TCP connections, an SSH banner, one GET of a web page, TLS and RDP certificates, a NetBIOS name query — and never try to log in. Nothing is saved until the administrator adds machines as hosts.
- **mRemoteNG imports** are for administrators. The file is parsed on the server with DTDs and external entities disabled. Its passwords are decrypted there and stored like any other credential, so they never come back to the browser.
- **Third-party browser code:** the Guacamole client and spice-html5 are vendored from official releases, with provenance recorded. The Guacamole release's signature was verified. noVNC (VNC consoles) is installed from npm, where it's published by the noVNC project itself.

## Deployment

- **HTTPS everywhere.** Every install serves HTTPS, and plain HTTP only redirects. The default certificate comes from a private CA that NKeeper generates per server (ECDSA P-256), whose key never leaves the server. You can use your own certificate instead.
- **Containers** run as non-root. PostgreSQL, the API and guacd publish no ports, and secrets are passed at run time, never baked into images.
- **HTTPS private CA:** the CA NKeeper makes is name-constrained to the server's own names and address ranges. A copy of its key can't sign a certificate that clients trusting it would accept for any other site. See [Installation](installation.md#https-and-certificates).
- **Native Linux:**
  - **The API** runs as an unprivileged `nkeeper` user, listening only on loopback behind nginx. Its program files are owned by root, so the service can't change them.
  - **systemd sandboxing:**
    - a read-only system, no new privileges and no capabilities;
    - no core dumps, so decrypted secrets never land on disk that way;
    - other users' processes are hidden from it;
    - only the address families and system calls a normal network service uses.
  - **PostgreSQL:** NKeeper signs in over the Unix socket as the `nkeeper` system user (peer authentication), so there's no database password to steal.
  - **Loopback:** guacd has no authentication, and the API trusts nginx's forwarded client address. So nftables refuses new loopback connections to guacd from anyone but the NKeeper service, and to the API from anyone but nginx (and root).
  - **Audit trail:** each audit event is also written to the service log, to forward to a log server. Linux audit rules record reads of the key-ring certificate and the CA key, and changes to NKeeper's program, settings and service.
- **IIS** runs NKeeper in its own app pool identity.
- **Diagnostics.** NKeeper keeps a file of errors and usage totals on its own disk, on by default, readable only by its account and administrators. It never sends it anywhere. Names and addresses in it are replaced with keyed tokens and secrets are removed, but free text can slip past redaction, so treat a download as internal until you've checked it. See [Administration](administration.md#diagnostics).

## If someone gets root

Assume anyone with root on the NKeeper server (or a shell as the `nkeeper` user) has every stored secret. They can:
- read the key-ring certificate and the database;
- read decrypted secrets from the API's memory;
- change the program to collect passwords as people type them.

No setting on that server prevents this. What the install does instead is limit the damage and leave a trail:

- **The private CA** is name-constrained, so its key is no use for impersonating other sites.
- **The audit trail** goes to the service log as well, written before the database row. Forward it off the server (see [Administration](administration.md#audit-log)): root can stop the forwarding, but not take back what was already sent.
- **Linux audit rules** (native Linux, not in containers) record it when someone reads the secrets' keys or changes NKeeper's files. Forward the audit log off the server too:
  - `nkeeper-keyring`: reads of the key-ring certificate. The NKeeper service reads it at each start, with no login user (`auid=unset`). Any read with a login user is someone at a console.
  - `nkeeper-ca`: reads of the CA key.
  - `nkeeper-config` and `nkeeper-program`: changes to settings, the service and the program.

  Search with `ausearch -i -k nkeeper-keyring`.

What's up to you:
- **Store credentials that are worth little alone:** per-host accounts rather than domain-wide ones, rotated local administrator passwords, and one-off logins (never stored) for the most important systems.
- **Prefer single sign-on to Active Directory sign-in, and leave RDP pass-through off unless you need it.** Then users' domain passwords never reach the server.
- **Restrict root:** keep access to the server, and to its hypervisor's console, to the few people who need it.
- **Watch the targets:** compare their sign-in logs with NKeeper's audit log. A sign-in from the NKeeper server with no matching NKeeper session means a credential was used outside NKeeper.
- **After a compromise,** treat everything stored as exposed. Rebuild the server rather than cleaning it, make a new key-ring certificate and CA, and change every stored credential.

## Known gaps

- **Data Protection keys aren't encrypted at rest in Docker and IIS installs.** They sit in the same database as the secrets they protect; native Linux installs encrypt them with a certificate. Doing the same for Docker and IIS is planned. Until then, protect the database and its backups like the credentials themselves, and never lose them: without the keys, stored secrets are unrecoverable.
- **The key certificate is a file on the server.** It protects database copies and backups, not a compromised server: anything that can read files as the `nkeeper` user (or root) can read it. Keeping it in a hardware module or key vault isn't supported yet.
- **Two-step sign-in is by email only.** A code sent by email protects against stolen passwords, not against someone who also controls the user's mailbox. Authenticator apps (TOTP) and security keys (WebAuthn) aren't supported yet, and the option is set per user by administrators, not enforced instance-wide. The [audit log](administration.md#audit-log) is in the database, so anyone with write access to the database could edit it; it isn't tamper-proof.
- **Web sessions** trust the proxied device's pages to behave like web pages. The isolation above limits what they can reach, but a malicious device page still runs in the user's browser on its own origin.
- **The session cookie lifetime** slides (8 hours, or 14 days with "Remember me"). There's no forced re-authentication for sensitive actions.
- **Rate limiting and session limits are in memory**, per API instance.
