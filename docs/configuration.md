# Configuration

- [API settings](#api-settings)
- [Docker Compose variables](#docker-compose-variables)
- [Where native installs keep things](#where-native-installs-keep-things)
- [Frontend build settings](#frontend-build-settings)

The setup scripts write all of this for you. Change settings by re-running the script with options where one exists. Otherwise edit the files below and restart NKeeper.

## API settings

The API reads `appsettings.json`, `appsettings.{Environment}.json`, user secrets (Development only) and environment variables. Environment variables use `Section__Key`; arrays use `__0`, `__1`, …. Every section is validated at start-up, and an invalid value stops the API with a message saying what's wrong.

| Setting (environment variable) | Default | Purpose |
| --- | --- | --- |
| `ConnectionStrings__NKeeper` | — (**required**) | PostgreSQL connection string |
| `Database__MigrateOnStartup` | `false` (`true` in Development and in every setup-script install) | Apply pending migrations at start-up |
| `DataProtection__CertificatePath` | empty (`/etc/nkeeper/data-protection.pem` in native Linux) | PEM file with an RSA certificate and its private key. The keys that encrypt stored credentials are encrypted with it before they're saved in the database. Keys stored before it was set are encrypted at start-up. Once set, NKeeper won't start without the same file. See [Security](security.md#stored-secrets). |
| `Authentication__CookieName` | `NKeeper.Session` | Session cookie name |
| `Authentication__SessionTimeout` | `08:00:00` | Sliding lifetime of a sign-in |
| `Authentication__RememberMeDuration` | `14.00:00:00` | Sliding lifetime with "Remember me" |
| `Authentication__RequireSecureCookies` | `true` (`false` in Development) | Mark the session cookie `Secure`. Keep `true` outside development. |
| `Cors__AllowedOrigins__0`, … | none (`http://localhost:5173` in Development) | Exact origins allowed to call the API with credentials, and to open session WebSockets |
| `RateLimiting__Login__PermitLimit` | `10` | Sign-in attempts per client IP per window |
| `RateLimiting__Login__Window` | `00:01:00` | Rate-limit window |
| `ForwardedHeaders__Enabled` | `false` (`true` in Compose and native Linux) | Trust `X-Forwarded-For`/`-Proto` from a reverse proxy |
| `ForwardedHeaders__KnownNetworks__0`, … | empty (any proxy) | CIDR ranges of trusted proxies |
| `ForwardedHeaders__ForwardLimit` | `1` | Proxy hops to unwind (`2` with another TLS proxy in front of the bundled nginx) |
| `Guacd__Host` / `Guacd__Port` | `localhost` / `4822` | Where guacd listens (`guacd` in Compose; `127.0.0.1` in native installs) |
| `Guacd__DriveDirectory` | set by the setup scripts and images; otherwise empty (uploads off) | A folder the API and guacd share, for files uploaded to RDP sessions. The API writes to it and empties it; guacd should have it read-only. |
| `Guacd__DrivePath` | the same as `Guacd__DriveDirectory` | That folder's path as guacd sees it, when it differs (guacd in a container and the API outside it) |
| `WebProxy__BaseDomain` | empty = `web.<the name NKeeper is opened with>` | Parent domain of web-session origins (`nkw-<id>.<domain>`). Must have a wildcard DNS record. |
| `WebProxy__IdleTimeout` | `00:03:00` | A web session ends after this long without requests or a check-in from its open NKeeper tab (sent every minute), i.e. once the browser has gone away |
| `WebProxy__MaxLifetime` | `12:00:00` | A web session ends this long after it started |
| `BootstrapAdmin__Enabled`, `__AllowOutsideDevelopment`, `__UserName`, `__Email`, `__Password` | disabled | First administrator; see [Administration](administration.md#the-first-administrator) |
| `ActiveDirectory__Enabled` | `false` | Let users sign in with their domain account; see [Administration](administration.md#active-directory-sign-in) |
| `ActiveDirectory__Domain` | — (**required** when enabled) | NetBIOS domain name, e.g. `CORP`. Accepted as `CORP\user` at sign-in, and sent as the domain of RDP sessions that use the user's sign-in. |
| `ActiveDirectory__DnsDomain` | — (**required** when enabled) | DNS domain name, e.g. `corp.example.com`. Sign-in binds as `user@DnsDomain`. |
| `ActiveDirectory__Server` / `__Port` | the DNS domain / `636` (LDAPS) or `389` | Domain controller to query |
| `ActiveDirectory__Transport` | `Ldaps` | `Ldaps`, `StartTls`, or `None` (clear text; refused unless `ActiveDirectory__AllowInsecureTransport` is `true`) |
| `ActiveDirectory__SearchBase` | from the DNS domain (`DC=corp,DC=example,DC=com`) | Where user accounts are looked up |
| `ActiveDirectory__RequiredGroup` | empty (any enabled domain user) | Distinguished name of the group allowed to sign in. Nested membership counts. |
| `ActiveDirectory__AdministratorsGroup` | empty (roles are assigned in NKeeper) | Distinguished name of a group whose members become NKeeper administrators. It's checked at every sign-in. |
| `ActiveDirectory__PassCredentialsToRemoteSessions` | `true` | Keep the user's domain password, encrypted, with their NKeeper session, so RDP can log in as them (**My sign-in**) |
| `ActiveDirectory__Timeout` | `00:00:10` | LDAP timeout |
| `SingleSignOn__Enabled` | `false` | Add a **Sign in with …** button for an OpenID Connect provider (Microsoft Entra ID, Okta, Google, Keycloak, Amazon Cognito); see [Administration](administration.md#single-sign-on) |
| `SingleSignOn__DisplayName` | `single sign-on` | The provider's name on the button, e.g. `Microsoft` |
| `SingleSignOn__Authority` | — (**required** when enabled) | The provider's issuer URL (`https://`), e.g. `https://login.microsoftonline.com/<tenant-id>/v2.0` |
| `SingleSignOn__ClientId` / `__ClientSecret` | — (**required** when enabled) / empty | The app registration's client id and secret. Without a secret, NKeeper signs in as a public client with PKCE only. |
| `SingleSignOn__Scopes__0`, `__1`, … | none | Scopes requested on top of `openid profile email` |
| `SingleSignOn__SubjectClaim` | `sub` | The claim that identifies a person for good. With Entra ID, `oid` survives recreating the app registration. |
| `SingleSignOn__UserNameClaim` / `__EmailClaim` | `preferred_username` / `email` | Where a new account's username and its email come from. The email is updated at every sign-in. |
| `SingleSignOn__GroupsClaim` | `groups` | The claim listing the user's groups; `roles` for Entra ID app roles |
| `SingleSignOn__RequiredGroups__0`, `__1`, … | none (anyone the provider signs in) | A user must be in one of these groups to sign in, as the provider sends them (Entra ID: group object ids) |
| `SingleSignOn__AdministratorGroups__0`, `__1`, … | none (roles are assigned in NKeeper) | Members of any of these groups become NKeeper administrators. It's checked at every sign-in. |
| `Auditing__RecordTerminalSessions` | `true` | Keep a playable recording of what SSH and Telnet sessions showed (output only, never keystrokes); see [Administration](administration.md#audit-log) |
| `Auditing__MaxRecordingMegabytes` | `50` | A recording stops growing at this size (the session goes on) |
| `Auditing__RetentionDays` | `365` | Audit events older than this are deleted (daily) |
| `Auditing__RecordingRetentionDays` | `90` | Recordings older than this are deleted (daily) |
| `Auditing__WriteToLog` | `true` | Also write each audit event to the API's log, for forwarding off the server; see [Administration](administration.md#audit-log) |
| `Diagnostics__Directory` | set by the setup scripts and images; otherwise `NKeeper/diagnostics` in the account's local app data | Where the diagnostics file is kept. It must be writable by the API and survive upgrades. Everything else about it is on the Settings page; see [Administration](administration.md#diagnostics). |
| `Health__Enabled` | `true` | Check every host's services in the background; see the [User guide](user-guide.md#health-and-wake-on-lan) |
| `Health__Interval` | `00:05:00` | Time between checks (1 minute to 1 day) |
| `Health__Timeout` | `00:00:05` | A service that hasn't answered by then counts as down |
| `Health__Parallelism` | `32` | Hosts checked at the same time |
| `ASPNETCORE_ENVIRONMENT` | `Production` in every install | `Development` enables the OpenAPI document and the developer error page |
| `ASPNETCORE_URLS` / `ASPNETCORE_HTTP_PORTS` | `8080` in the container; `http://127.0.0.1:5080` in native Linux | Where the API listens (behind nginx) |
| `Logging__LogLevel__Default` | `Information` | Log level (`Microsoft.AspNetCore` is `Warning`) |

Fixed limits per user: 20 SSH/RDP/VNC sessions, 20 web sessions and 10 VM consoles. VM consoles close after 5 minutes with no open channel, and after 12 hours at most.

## Docker Compose variables

These go in `.env` in the repository folder. [.env.example](../.env.example) lists them all with comments.

| Variable | Default | Purpose |
| --- | --- | --- |
| `POSTGRES_DB` / `POSTGRES_USER` | `nkeeper` | Database and login names |
| `POSTGRES_PASSWORD` | — (**required**) | Database password, letters and digits. PostgreSQL only reads it when its volume is first created. |
| `POSTGRES_DEV_PORT` / `GUACD_DEV_PORT` | `5432` / `4822` | Loopback ports for local development (`docker-compose.dev.yml`) |
| `NKEEPER_HTTP_BIND` / `NKEEPER_HTTP_PORT` | `127.0.0.1` / `8080` | Plain-HTTP port of the app, for local use or an outer proxy |
| `NKEEPER_HTTPS_BIND` / `NKEEPER_HTTPS_PORT` | `127.0.0.1` / `8443` (setup script: `0.0.0.0` / `443`) | HTTPS |
| `NKEEPER_HTTP_REDIRECT_PORT` | `8081` (setup script: `80`) | Plain HTTP that redirects to HTTPS (same bind address as HTTPS) |
| `NKEEPER_SERVER_NAMES` | `localhost` | Space-separated names and IPs clients use. The private-CA certificate covers them and `*.web.<name>`. |
| `NKEEPER_WEB_BASE_DOMAIN` | empty | `WebProxy__BaseDomain`, which the certificate also covers |
| `NKEEPER_MIGRATE_ON_STARTUP` | `true` | `Database__MigrateOnStartup` |
| `NKEEPER_REQUIRE_SECURE_COOKIES` | `true` | `Authentication__RequireSecureCookies` |
| `NKEEPER_BOOTSTRAP_ADMIN_*` | disabled | First administrator |
| `VITE_API_BASE_URL` | empty | Frontend build setting (see below) |

Other API settings can be added to the `backend` service's `environment` in a `docker-compose.override.yml`, which is git-ignored and read automatically.

## Where native installs keep things

| | Native Linux | IIS (Windows) |
| --- | --- | --- |
| Application | `/opt/nkeeper/api`, `/opt/nkeeper/frontend` | `C:\inetpub\nkeeper` (frontend in `wwwroot`) |
| Settings and secrets | `/etc/nkeeper/nkeeper.env` (root only; systemd `EnvironmentFile`) | `C:\inetpub\nkeeper\web.config` (administrators and the app pool only) |
| Key certificate | `/etc/nkeeper/data-protection.pem` (owner root, readable by `nkeeper`); encrypts the stored keys | none: the keys are stored unencrypted |
| Setup state | the same file | `C:\ProgramData\NKeeper\state.json` (administrators only) |
| Diagnostics file | `/var/lib/nkeeper/diagnostics` (user `nkeeper` only) | `C:\ProgramData\NKeeper\diagnostics` (administrators and the app pool only) |
| Service | `nkeeper.service` (systemd), user `nkeeper` | IIS site **NKeeper**, app pool **NKeeper**; redirect site **NKeeper HTTP redirect** |
| Web server config | `/etc/nginx/conf.d/nkeeper.conf`, `nkeeper-tls.conf`, `/etc/nginx/snippets/nkeeper/` | IIS bindings |
| Certificates | `/etc/nginx/nkeeper-tls/` (`ca.crt`, `server.crt`, or your `custom.crt`) | `LocalMachine\My` (and the CA in `LocalMachine\Root`) |
| guacd | container `nkeeper-guacd` (Docker) or service `nkeeper-guacd` (Podman), `127.0.0.1:4822` | container `nkeeper-guacd` in Docker Desktop |
| Build cache | `/var/cache/nkeeper-build` | `C:\ProgramData\NKeeper\build` |

After editing a settings file: `sudo systemctl restart nkeeper` (Linux), or recycle the **NKeeper** app pool (IIS). On Linux, re-running the setup script rewrites the settings it manages and keeps the rest. Under IIS it regenerates `web.config` completely, so re-apply manual additions afterwards.

## Frontend build settings

- `VITE_API_BASE_URL` (build time): leave empty so the browser calls `/api` on the same origin, which is recommended and what every install does. Set it only to call the API cross-origin in development.
- `DEV_API_PROXY_TARGET` (`frontend/.env.local`, development only): where the Vite dev server proxies `/api`. The default is `http://localhost:5080`.
- The product name and tagline are in [frontend/src/app/config.ts](../frontend/src/app/config.ts).
