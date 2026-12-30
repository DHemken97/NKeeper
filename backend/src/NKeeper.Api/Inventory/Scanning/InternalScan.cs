using System.Globalization;
using System.Net;
using NKeeper.Api.Contracts.Inventory;
using NKeeper.Api.RemoteSessions;
using NKeeper.Api.Ssh;
using NKeeper.Infrastructure.Inventory;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace NKeeper.Api.Inventory.Scanning;

/// <summary>
/// An internal scan: one SSH connection to the host running one read-only shell script, which reads
/// the host's own state (hostname, OS, network interfaces, listening ports, local users). It sends
/// nothing to the network itself, so on the wire it is just an SSH login, like any admin's.
/// Linux and other Unix systems with a POSIX shell are supported. A login that lands in Windows
/// (OpenSSH for Windows: cmd or PowerShell) is scanned with <see cref="WindowsSshScan"/> instead.
/// </summary>
internal static class InternalScan
{
    private const string End = "end";
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(70);

    /// <summary>How long the script may run on the host, which ends it there; less than <see cref="CommandTimeout"/>.</summary>
    private const int ScriptSeconds = 60;

    /// <summary>The part of <see cref="Script"/> that reads a Dell server's iDRAC address; run again after installing ipmitool.</summary>
    private const string IdracSection = """
        s idrac
        # A Dell server's own iDRAC, asked over the server's internal bus (IPMI, or Dell's racadm), as root.
        # Only what's installed is used, and no driver is loaded.
        case "$(cat /sys/class/dmi/id/sys_vendor 2>/dev/null)" in Dell*)
          printf 'model %s\n' "$(cat /sys/class/dmi/id/product_name 2>/dev/null)"
          p=''; [ "$(id -u)" = 0 ] || p='sudo -n'
          command -v timeout >/dev/null 2>&1 && t='timeout 10' || t=''
          i=''; for c in "$(command -v ipmitool 2>/dev/null)" /usr/bin/ipmitool /usr/sbin/ipmitool /sbin/ipmitool; do [ -n "$i" ] || { [ -x "$c" ] && i=$c; }; done
          r=''; for c in "$(command -v racadm 2>/dev/null)" /opt/dell/srvadmin/bin/idracadm7 /opt/dell/srvadmin/sbin/racadm; do [ -n "$r" ] || { [ -x "$c" ] && r=$c; }; done
          if [ -z "$i$r" ]; then echo notool
          elif ! $p true 2>/dev/null; then echo noroot
          else
            a=''
            [ -z "$i" ] || a=$($p $t "$i" lan print 1 2>/dev/null | sed -n 's/^IP Address  *: *\([0-9.]*\).*/\1/p' | head -n 1)
            case "$a" in ''|0.0.0.0) [ -z "$r" ] || a=$($p $t "$r" getniccfg 2>/dev/null | sed -n 's/^IP Address  *= *\([0-9.]*\).*/\1/p' | head -n 1) ;; esac
            printf 'address %s\n' "$a"
          fi ;;
        esac
        """;

    private const string SectionFunction = """s() { printf '\n@@%s\n' "$1"; }""";

    /// <summary>How long installing ipmitool may take on the host: two tries, and refreshing apt's lists between them.</summary>
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromSeconds(330);

    /// <summary>
    /// Installs ipmitool when it's missing, and loads the kernel's IPMI driver when its device isn't there
    /// (until the next restart). Prints "installed", "failed reason", "nomanager" or "noroot", or nothing
    /// when it was there already. Each step has its own time limit on the host, so an install isn't cut off
    /// half-way when the scan is stopped: it finishes by itself.
    /// </summary>
    internal const string IpmitoolScript = """
        PATH=$PATH:/usr/sbin:/sbin
        p=''; [ "$(id -u)" = 0 ] || p='sudo -n'
        $p true 2>/dev/null </dev/null || { echo noroot; exit 0; }
        command -v timeout >/dev/null 2>&1 || { echo 'failed the host has no timeout command'; exit 0; }
        if ! command -v ipmitool >/dev/null 2>&1; then
          if command -v apt-get >/dev/null 2>&1; then
            get() { $p timeout -k 20 100 env DEBIAN_FRONTEND=noninteractive NEEDRESTART_SUSPEND=1 apt-get -y -q --no-install-recommends -o DPkg::Lock::Timeout=30 install ipmitool </dev/null 2>&1; }
            # The package lists may be old or never fetched; a source that can't be read doesn't matter if another has it.
            o=$(get) || { $p timeout -k 5 60 apt-get -q update </dev/null >/dev/null 2>&1; o=$(get); }
          elif command -v dnf >/dev/null 2>&1; then o=$($p timeout -k 20 240 dnf -y -q install ipmitool </dev/null 2>&1)
          elif command -v yum >/dev/null 2>&1; then o=$($p timeout -k 20 240 yum -y -q install ipmitool </dev/null 2>&1)
          elif command -v zypper >/dev/null 2>&1; then o=$($p timeout -k 20 240 zypper -n -q install ipmitool </dev/null 2>&1)
          else echo nomanager; exit 0
          fi
          hash -r
          if command -v ipmitool >/dev/null 2>&1; then echo installed
          else printf 'failed %s\n' "$(printf '%s\n' "$o" | grep -v '^ *$' | tail -n 1 | cut -c1-300)"; exit 0
          fi
        fi
        [ -e /dev/ipmi0 ] || [ -e /dev/ipmi/0 ] || [ -e /dev/ipmidev/0 ] || $p timeout 20 modprobe -a ipmi_si ipmi_devintf >/dev/null 2>&1 </dev/null
        exit 0
        """;

    /// <summary>
    /// Each section starts with a "@@name" line. Every command is a local query: `ip route show`
    /// reads the routing table, `ss`/`netstat` list sockets, and nothing probes other machines.
    /// </summary>
    internal const string Script = """
        s() { printf '\n@@%s\n' "$1"; }
        s hostname; hostname -f 2>/dev/null || hostname 2>/dev/null || uname -n
        s os
        if [ -r /etc/os-release ]; then (. /etc/os-release; echo "${PRETTY_NAME:-$NAME $VERSION}")
        elif command -v sw_vers >/dev/null 2>&1; then echo "$(sw_vers -productName) $(sw_vers -productVersion)"; fi
        s kernel; uname -srm 2>/dev/null
        s connection; echo "$SSH_CONNECTION"
        s addresses; ip -o addr show 2>/dev/null
        s macs; for i in /sys/class/net/*; do [ -r "$i/address" ] && printf '%s %s\n' "${i##*/}" "$(cat "$i/address")"; done 2>/dev/null
        s vlans; ip -d -o link show type vlan 2>/dev/null
        # What VLAN each bridge port puts its machine's untagged traffic on (VLAN-aware bridges).
        s bridgevlans; bridge vlan show 2>/dev/null | awk 'NF && !/^[ \t]/ { n = $1 } { for (i = 2; i <= NF; i++) if ($i == "PVID") print n, $(i - 1) }'
        s route; ip route show default 2>/dev/null
        s listening; ss -Hltn 2>/dev/null || netstat -ltn 2>/dev/null
        # Open TCP connections, for the ones this host opened (the dependency map).
        s established; ss -Htn state established 2>/dev/null || netstat -tn 2>/dev/null | grep ESTABLISHED
        s uidmin; sed -n 's/^UID_MIN[[:space:]]*//p' /etc/login.defs 2>/dev/null
        s users; getent passwd 2>/dev/null || cat /etc/passwd 2>/dev/null
        s libvirt; command -v virsh >/dev/null 2>&1 && echo yes
        s sqlserver
        # SQL Server on Linux: installed, its configured port, and the ports its process listens on
        # (seeing another user's process needs root: sudo only where it needs no password).
        [ -x /opt/mssql/bin/sqlservr ] && echo installed
        sed -n 's/^[[:space:]]*tcpport[[:space:]]*=[[:space:]]*\([0-9]*\).*/tcpport \1/p' /var/opt/mssql/mssql.conf 2>/dev/null
        (sudo -n ss -Hltnp 2>/dev/null || ss -Hltnp 2>/dev/null) | grep '"sqlservr"' | awk '{print "listen", $4}'
        s oracle
        # Oracle: its databases (/etc/oratab), running instances (ora_pmon_<SID>), the ports its listener
        # listens on, and the services the listener offers (lsnrctl, as this login: it may not be allowed).
        sed -n 's/^\([A-Za-z][A-Za-z0-9_$#]*\):\([^:]*\):.*/oratab \1 \2/p' /etc/oratab 2>/dev/null
        ps -eo args 2>/dev/null | sed -n 's/^ora_pmon_\([A-Za-z0-9_$#]*\).*/pmon \1/p'
        (sudo -n ss -Hltnp 2>/dev/null || ss -Hltnp 2>/dev/null) | grep '"tnslsnr"' | awk '{print "listen", $4}'
        command -v timeout >/dev/null 2>&1 && t='timeout 15' || t=''
        for h in $(sed -n 's/^[A-Za-z][^:]*:\([^:]*\):.*/\1/p' /etc/oratab 2>/dev/null | sort -u); do
          [ -x "$h/bin/lsnrctl" ] && ORACLE_HOME="$h" $t "$h/bin/lsnrctl" status 2>/dev/null | sed -n 's/^Service "\([^"]*\)" has.*/service \1/p'
        done
        s virt; systemd-detect-virt 2>/dev/null
        s cpus; nproc 2>/dev/null || getconf _NPROCESSORS_ONLN 2>/dev/null
        s memory
        # Installed memory (lsmem) is closer to what the hardware has than the kernel's MemTotal.
        printf 'online %s\n' "$(lsmem -b --summary=only 2>/dev/null | sed -n 's/^Total online memory:[[:space:]]*//p')"
        sed -n 's/^MemTotal:[[:space:]]*\([0-9]*\).*/memtotal \1/p' /proc/meminfo 2>/dev/null
        printf 'bytes %s\n' "$(sysctl -n hw.memsize 2>/dev/null)"
        s serial
        # Only root may read it on most systems; sudo is tried only where it needs no password.
        f=/sys/class/dmi/id/product_serial
        if [ -r "$f" ]; then cat "$f"; elif [ -e "$f" ]; then sudo -n cat "$f" 2>/dev/null || echo '(unreadable)'; fi
        """ + "\n" + IdracSection + "\n" + """
        s libvirtvms
        if command -v virsh >/dev/null 2>&1; then
          v='virsh -r -c qemu:///system'; $v uri >/dev/null 2>&1 || v='virsh -c qemu:///system'
          # A list that can't be read is marked, so VMs NKeeper links here aren't taken to be gone.
          l=$($v list --all --uuid 2>/dev/null) || echo unreadable
          for u in $l; do
            # Addresses come from the node's own DHCP leases and ARP table (local reads); vCPUs and
            # memory (KiB) are what the domain is given. VLAN tags are in its definition (Open vSwitch).
            c=$($v domiflist "$u" 2>/dev/null | awk 'NR > 2 && $5 ~ /:/ { print $1, $2, $3, $5 }')
            a=$( { $v domifaddr "$u" --source lease; $v domifaddr "$u" --source arp; } 2>/dev/null | awk '$3 ~ /^ipv/')
            printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$u" "$($v domname "$u" 2>/dev/null)" "$($v domstate "$u" 2>/dev/null | head -n 1)" \
              "$(printf '%s\n' "$c" | awk 'NF { printf "%s,", $4 }')" \
              "$(printf '%s\n' "$a" | awk 'NF { split($4, a, "/"); printf "%s,", a[1] }')" \
              "$($v dominfo "$u" 2>/dev/null | awk -F': *' '/^CPU\(s\)/ { c = $2 } /^Max memory/ { split($2, m, " ") } END { printf "%s\t%s", c, m[1] }')" \
              "$(printf '%s\n' "$a" | awk 'NF { printf "%s=%s,", $2, $4 }')" \
              "$($v dumpxml "$u" 2>/dev/null | awk -F"['\"]" '/<interface / { m = ""; n = 0 } /<mac address=/ { m = $2 } /<tag id=/ { t = $2; n++ } /<\/interface>/ && n == 1 { printf "%s=%s,", m, t; n = 0 }')" \
              "$(printf '%s\n' "$c" | while read -r i t b m; do
                # Each card's port on the host, and the bridge (or interface) it's connected to.
                [ -n "$m" ] || continue
                if [ -e "/sys/class/net/$i/master" ]; then b=$(basename "$(readlink "/sys/class/net/$i/master")")
                elif [ "$t" = network ]; then b=; fi
                printf '%s=%s|%s,' "$m" "$i" "$b"
              done)"
          done
        fi
        s proxmox
        if [ -d /etc/pve/nodes ]; then
          # The cluster file system's copy is root's; corosync's own is readable by everyone.
          c=/etc/pve/corosync.conf; [ -r "$c" ] || c=/etc/corosync/corosync.conf
          printf 'cluster\t%s\n' "$(sed -n 's/^[[:space:]]*cluster_name:[[:space:]]*//p' "$c" 2>/dev/null | head -n 1)"
          printf 'node\t%s\n' "$(uname -n | cut -d. -f1)"
          # The cluster's nodes, with the address corosync reaches each on.
          awk '$1 == "nodelist" { n = 1 } n && $1 == "name:" { name = $2 } n && $1 == "ring0_addr:" { addr = $2 }
            n && $1 == "}" && name != "" { printf "member\t%s\t%s\n", name, addr; name = ""; addr = "" }' "$c" 2>/dev/null
          for f in /etc/pve/nodes/*/qemu-server/*.conf /etc/pve/nodes/*/lxc/*.conf; do
            [ -e "$f" ] || continue
            [ -r "$f" ] || { echo unreadable; continue; }
            n=${f#/etc/pve/nodes/}; n=${n%%/*}; id=${f##*/}; id=${id%.conf}
            case $f in */lxc/*) kind=lxc ;; *) kind=qemu ;; esac
            name=$(sed -n '/^\[/q; s/^name:[[:space:]]*//p; s/^hostname:[[:space:]]*//p' "$f" | head -n 1)
            macs=$(sed -n '/^\[/q; /^net[0-9]*:/p' "$f" | grep -oE '([0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}' | tr '\n' ',')
            # Static addresses: containers' ip=/ip6=, and VMs' cloud-init ipconfigN.
            ips=$(sed -n '/^\[/q; /^net[0-9]*:/p; /^ipconfig[0-9]*:/p' "$f" | grep -oE 'ip6?=[^,/ ]+' | cut -d= -f2 | grep -vE '^(dhcp|auto|manual)$' | tr '\n' ',')
            # Resources as configured: cores and sockets (VMs default to 1 x 1), memory in MiB.
            cores=$(sed -n '/^\[/q; s/^cores:[[:space:]]*//p' "$f" | head -n 1)
            sockets=$(sed -n '/^\[/q; s/^sockets:[[:space:]]*//p' "$f" | head -n 1)
            mem=$(sed -n '/^\[/q; s/^memory:[[:space:]]*\(current=\)\{0,1\}\([0-9]*\).*/\2/p' "$f" | head -n 1)
            # The network cards as configured, with their VLAN tags.
            nets=$(sed -n '/^\[/q; /^net[0-9]*:/p; /^ipconfig[0-9]*:/p' "$f" | tr '\n\t' '; ')
            printf 'vm\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$kind" "$n" "$id" "$name" "$macs" "$ips" "$cores" "$sockets" "$mem" "$nets"
          done
        fi
        s neighbors
        # The host's existing neighbour (ARP/NDP) table: machines it has talked to, read locally.
        ip neigh show 2>/dev/null || arp -an 2>/dev/null
        s end
        """;

    /// <summary>
    /// Runs the script with sh whatever the login shell is (bash, zsh, fish...), and ends it on the host
    /// itself, with everything it started, before NKeeper stops waiting: a command that hangs there
    /// (e.g. virsh) isn't left running. Systems without <c>timeout</c> (macOS) run it as it is.
    /// </summary>
    private static readonly string Command =
        $"sh -c 'timeout -k 1 5 true 2>/dev/null && exec timeout -k 5 {ScriptSeconds} sh -c \"$1\"; exec sh -c \"$1\"' sh {SshScript.Quote(Script)}";

    private static readonly string[] NoLoginShells = ["nologin", "false", "sync", "shutdown", "halt"];

    /// <param name="reachedAt">The address NKeeper reached the host on (Windows' network adapters are matched to it).</param>
    /// <param name="captureSeconds">How long to watch for new outgoing connections afterwards (Linux only); 0 not to.</param>
    /// <param name="beforeInstall">Called before installing ipmitool on a PowerEdge that needs it; null not to install it.</param>
    public static async Task<ScanFindings> RunAsync(
        SshClient client, string reachedAt, int captureSeconds, Func<Task>? beforeInstall, CancellationToken cancellationToken)
    {
        var findings = await RunScriptAsync(client, reachedAt, cancellationToken);
        if (beforeInstall is not null && findings.NeedsIpmitool)
        {
            await beforeInstall();
            findings = await InstallIpmitoolAsync(client, findings, cancellationToken);
        }

        // Windows hosts were scanned by WindowsSshScan: their findings have no own addresses to tell connections by.
        if (captureSeconds <= 0 || findings.OwnAddresses.Count == 0)
        {
            return findings;
        }

        var (seen, problem) = await ConnectionCapture.RunAsync(client, captureSeconds, cancellationToken);
        var captured = ConnectionCapture.Attribute(seen, findings.OwnAddresses, findings.Guests);
        return findings with
        {
            Connections = ConnectionCapture.Distinct([.. findings.Connections, .. captured]),
            Notes = problem is null ? findings.Notes : [.. findings.Notes, problem],
        };
    }

    private static async Task<ScanFindings> InstallIpmitoolAsync(SshClient client, ScanFindings findings, CancellationToken cancellationToken)
    {
        string result;
        try
        {
            (_, result, _) = await SshScript.RunAsync(client, $"exec sh -c {SshScript.Quote(IpmitoolScript)}", InstallTimeout, "Installing ipmitool", cancellationToken);
        }
        catch (SessionException ex) when (ex.Code == SessionErrorCodes.Timeout)
        {
            return findings with { Notes = [.. findings.Notes, "Installing ipmitool didn't finish in time."] };
        }

        var (_, idrac, _) = await SshScript.RunAsync(
            client, $"exec sh -c {SshScript.Quote(SectionFunction + "\n" + IdracSection)}", CommandTimeout, "Reading the iDRAC's address", cancellationToken);
        return AfterInstall(findings, result, idrac);
    }

    /// <summary>The findings with what installing ipmitool did, and the iDRAC's address read again.</summary>
    internal static ScanFindings AfterInstall(ScanFindings findings, string result, string idracOutput)
    {
        var notes = findings.Notes.Where(n => !n.StartsWith(IdracNote, StringComparison.Ordinal)).ToList();
        var lines = result.Split('\n').Select(l => l.Trim()).ToList();
        if (lines.Contains("installed"))
        {
            notes.Add("ipmitool was installed on this host, to read its iDRAC's address.");
        }
        else if (lines.Contains("nomanager"))
        {
            notes.Add("ipmitool couldn't be installed: this host has none of apt, dnf, yum and zypper.");
        }
        else if (lines.FirstOrDefault(l => l.StartsWith("failed", StringComparison.Ordinal)) is { } failed)
        {
            notes.Add($"ipmitool couldn't be installed: {(failed.Length > 7 ? failed[7..] : "the package manager gave no reason")}");
        }

        var address = IdracAddress(Lines(Sections(idracOutput), "idrac"), notes);
        return findings with { IdracAddress = address, NeedsIpmitool = address is null, Notes = notes };
    }

    private static async Task<ScanFindings> RunScriptAsync(SshClient client, string reachedAt, CancellationToken cancellationToken)
    {
        var shell = await WindowsSshScan.DetectAsync(client, cancellationToken);
        if (shell.IsWindows)
        {
            return await WindowsSshScan.RunAsync(client, reachedAt, shell, cancellationToken);
        }

        using var command = await HostCommand.CreateAsync(client, Command, cancellationToken);
        command.CommandTimeout = CommandTimeout;
        try
        {
            await command.ExecuteAsync(cancellationToken);
        }
        catch (SshOperationTimeoutException)
        {
            throw new SessionException(SessionErrorCodes.Timeout, "The host didn't finish the scan in time.");
        }

        // What timeout exits with when it had to end the script (124), or kill it (137).
        if (command.ExitStatus is 124 or 137)
        {
            throw new SessionException(SessionErrorCodes.Timeout, "The host didn't finish the scan in time.");
        }

        var findings = Parse(command.Result);
        findings = findings with
        {
            Interfaces = HostInterfaces.ToResponse(ScannedInterfaces.WithNat(HostInterfaces.FromResponse(findings.Interfaces), reachedAt, findings.IpAddress)),
        };
        return shell.Shell is { } name ? findings with { Notes = [.. findings.Notes, $"SSH logged in to {name}; the scan ran with sh."] } : findings;
    }

    /// <summary>Turns the script's output into findings.</summary>
    /// <exception cref="SessionException">The host has no POSIX shell (e.g. Windows).</exception>
    internal static ScanFindings Parse(string output)
    {
        var sections = Sections(output);
        if (!sections.ContainsKey(End))
        {
            throw new SessionException(
                SessionErrorCodes.ConnectionFailed,
                "The host didn't run the scan. Internal scans over SSH need a POSIX shell (sh) on Linux and other Unix systems, or Windows PowerShell on Windows.");
        }

        var notes = new List<string>();
        var hostname = First(sections, "hostname") is { } name && name != "localhost" && !name.Contains(' ', StringComparison.Ordinal) ? name : null;
        var os = First(sections, "os") ?? First(sections, "kernel");

        // SSH_CONNECTION is "client_ip client_port server_ip server_port": the address we reached.
        var connection = First(sections, "connection")?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var serverIp = connection is { Length: 4 } ? NormalizeIp(connection[2]) : null;
        var clientIp = connection is { Length: 4 } ? NormalizeIp(connection[0]) : null;
        var sshPort = connection is { Length: 4 } && int.TryParse(connection[3], CultureInfo.InvariantCulture, out var p) ? p : (int?)null;

        var mac = FindMac(sections, serverIp, notes);
        var hasLibvirt = First(sections, "libvirt") == "yes";
        var isProxmoxNode = Lines(sections, "proxmox").Any(l => l.StartsWith("node	", StringComparison.Ordinal));
        var isKvmHost = hasLibvirt || isProxmoxNode;

        var ports = new SortedSet<int>();
        var listeningPorts = new HashSet<int>();
        foreach (var line in Lines(sections, "listening"))
        {
            // ss -Hltn and netstat -ltn both have the local address:port as the fourth column.
            var columns = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (columns.Length >= 4 && SplitEndpoint(columns[3]) is var (address, port))
            {
                listeningPorts.Add(port);
                if (!IsLoopback(address))
                {
                    ports.Add(port);
                }
            }
        }

        if (isKvmHost && ports.RemoveWhere(port => port is >= 5900 and <= 5999) > 0)
        {
            notes.Add("Ports 5900 and up were left out: on a KVM host they're virtual machines' consoles. Open them from the KVM service instead.");
        }

        if (Lines(sections, "listening").Count == 0)
        {
            notes.Add("The listening ports couldn't be read (neither ss nor netstat is available).");
        }

        var sqlProcessPorts = Lines(sections, "sqlserver")
            .Where(l => l.StartsWith("listen ", StringComparison.Ordinal))
            .Select(l => SplitEndpoint(l[7..].Trim()))
            .Where(e => e is { } endpoint && !IsLoopback(endpoint.Item1))
            .Select(e => e!.Value.Item2)
            .ToHashSet();
        var sqlConfigured = Lines(sections, "sqlserver").FirstOrDefault(l => l.StartsWith("tcpport ", StringComparison.Ordinal)) is { } configured
            ? SqlServerInstances.Port(configured[8..])
            : null;
        var sqlInstance = SqlServerInstances.OnLinux(sqlProcessPorts, sqlConfigured, Lines(sections, "sqlserver").Contains("installed"), ports, notes);
        var scannedPorts = SqlServerInstances.Apply(ports.Select(ScanPorts.Describe), sqlInstance is null ? [] : [sqlInstance], notes);
        var oracleListens = Lines(sections, "oracle")
            .Where(l => l.StartsWith("listen ", StringComparison.Ordinal))
            .Select(l => SplitEndpoint(l[7..].Trim()))
            .Where(e => e is { } endpoint && !IsLoopback(endpoint.Item1))
            .Select(e => e!.Value.Item2)
            .ToHashSet();
        scannedPorts = OracleDatabases.Apply(scannedPorts, Lines(sections, "oracle"), oracleListens, notes);

        var uidMin = int.TryParse(First(sections, "uidmin"), CultureInfo.InvariantCulture, out var min) ? min : 1000;
        var users = new List<ScannedUser>();
        foreach (var line in Lines(sections, "users"))
        {
            var fields = line.Split(':');
            if (fields.Length < 7 || !int.TryParse(fields[2], CultureInfo.InvariantCulture, out var uid))
            {
                continue;
            }

            var shell = fields[6];
            var canLogIn = !NoLoginShells.Any(s => shell.EndsWith(s, StringComparison.Ordinal));
            if (canLogIn && fields[0].Length > 0 && (uid == 0 || (uid >= uidMin && uid != 65534)))
            {
                var fullName = fields[4].Split(',')[0].Trim();
                users.Add(new ScannedUser(fields[0], uid, fullName.Length > 0 ? fullName : null, shell.Length > 0 ? shell : "/bin/sh"));
            }
        }

        if (isKvmHost)
        {
            var via = sshPort is { } port ? $" on port {port}" : "";
            notes.Add(isProxmoxNode
                ? $"This is a Proxmox VE node, so it can be a KVM host, reached over SSH{via} (as root, or a user who may use sudo)."
                : $"libvirt (virsh) is installed, so this can be a KVM host, reached over SSH{via}.");
        }

        var virtualization = First(sections, "virt") is { } virt && virt != "none" ? virt : null;
        var guests = ParseGuests(sections, notes);
        var idracLines = Lines(sections, "idrac");
        var idracAddress = virtualization is null ? IdracAddress(idracLines, notes) : null;
        var guestListIncomplete = Lines(sections, "libvirtvms").Contains("unreadable") || Lines(sections, "proxmox").Contains("unreadable");
        var neighbors = ParseNeighbors(sections, OwnAddresses(sections, serverIp, clientIp), notes);
        // Only the host's interfaces: NKeeper's own address (the SSH client) is a real destination.
        var ownAddresses = OwnAddresses(sections, serverIp, null);
        var connections = ConnectionCapture.FromSockets(Lines(sections, "established"), listeningPorts, ownAddresses);
        var clusterNodes = ParseClusterNodes(sections, neighbors);
        var cpus = PositiveInt(First(sections, "cpus"));
        // A VM's "serial number" is made up by its hypervisor: only hardware's is worth recording.
        var serial = virtualization is null ? Serial(First(sections, "serial"), notes) : null;
        return new ScanFindings(
            hostname, serverIp, mac, os, scannedPorts, isKvmHost, users, notes, virtualization, guests, neighbors, cpus, MemoryMiB(sections), serial)
        {
            GuestListIncomplete = guestListIncomplete,
            ClusterNodes = clusterNodes,
            Connections = connections,
            OwnAddresses = ownAddresses,
            Interfaces = HostInterfaces.ToResponse(ScannedInterfaces.OnLinux(Lines(sections, "addresses"), Lines(sections, "macs"), Lines(sections, "vlans"), Lines(sections, "route"), Lines(sections, "neighbors"))),
            IdracAddress = idracAddress,
            NeedsIpmitool = virtualization is null && idracAddress is null && IsPowerEdge(idracLines) && !idracLines.Contains("noroot"),
            ProxmoxCluster = Lines(sections, "proxmox").Select(l => l.Split('	', 2)).FirstOrDefault(f => f[0] == "cluster" && f.Length == 2)?[1].Trim() is { Length: > 0 } cluster
                ? cluster[..Math.Min(cluster.Length, HostTag.ValueMaxLength)]
                : null,
        };
    }

    /// <summary>Installed memory (lsmem, bytes), else the kernel's MemTotal (KiB), else macOS's hw.memsize (bytes), in MiB.</summary>
    private static int? MemoryMiB(Dictionary<string, List<string>> sections)
    {
        long? Value(string key) =>
            Lines(sections, "memory").Select(l => l.Split(' ', 2)).FirstOrDefault(f => f[0] == key && f.Length == 2) is { } found
            && long.TryParse(found[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : null;

        var mib = Value("online") is { } online ? online / (1024 * 1024)
            : Value("memtotal") is { } kib ? kib / 1024
            : Value("bytes") is { } bytes ? bytes / (1024 * 1024)
            : (long?)null;
        return mib is > 0 and <= int.MaxValue ? (int)mib : null;
    }

    private const string IdracNote = "This is a Dell server, but its iDRAC";

    private static bool IsPowerEdge(List<string> idracLines) => idracLines.Any(l => l.StartsWith("model PowerEdge", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A Dell server's iDRAC address, or null. When it couldn't be read, a note says how to get it, but only
    /// for PowerEdge servers: Dell's desktops have no iDRAC.
    /// </summary>
    private static string? IdracAddress(List<string> lines, List<string> notes)
    {
        if (lines.FirstOrDefault(l => l.StartsWith("address ", StringComparison.Ordinal))?[8..].Trim() is { } address && IPAddress.TryParse(address, out var ip) && ip.ToString() == address && ConnectionCapture.IsWorthKeeping(address))
        {
            return address;
        }

        if (IsPowerEdge(lines))
        {
            notes.Add(lines.Contains("notool") ? IdracNote + "'s address couldn't be read: that needs ipmitool on the server (e.g. apt install ipmitool, or dnf install ipmitool). A scan installs it when its option for that is ticked."
                : lines.Contains("noroot") ? IdracNote + "'s address can only be read as root: scan as root, or as a user who may use sudo."
                : IdracNote + " didn't give an address: it may have no network set up, or the server's IPMI driver isn't loaded (modprobe ipmi_si ipmi_devintf).");
        }

        return null;
    }

    /// <summary>Placeholders firmware ships when no serial number was set.</summary>
    private static readonly string[] SerialPlaceholders =
        ["to be filled by o.e.m.", "default string", "system serial number", "not specified", "not applicable", "none", "n/a", "0123456789", "chassis serial number"];

    /// <summary>A real serial number, or null for empty values and firmware placeholders.</summary>
    internal static string? Serial(string? value, List<string>? notes = null)
    {
        if (value == "(unreadable)")
        {
            notes?.Add("The serial number can only be read as root: scan as root, or as a user who may use sudo (without a password, or with the password saved on the credential), to record it.");
            return null;
        }

        var serial = value?.Trim();
        return string.IsNullOrEmpty(serial) || serial.Length > 128 || serial.All(c => c is '0' or ' ' or '.' or '-')
            || SerialPlaceholders.Contains(serial, StringComparer.OrdinalIgnoreCase)
            ? null
            : serial;
    }

    private static int? PositiveInt(string? value) =>
        int.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 ? number : null;

    /// <summary>libvirt domains ("uuid\tname\tstate\tmac,\tip,\tvcpus\tKiB\tmac=ip,\tmac=vlan,\tmac=port|bridge,") and Proxmox VMs/containers ("vm\tkind\tnode\tid\tname\tmac,\tip,\tcores\tsockets\tMiB\tnetN: ...;ipconfigN: ...;").</summary>
    private static List<ScannedGuest> ParseGuests(Dictionary<string, List<string>> sections, List<string> notes)
    {
        var guests = new List<ScannedGuest>();
        var bridges = new BridgeVlans(Lines(sections, "vlans"), Lines(sections, "bridgevlans"));
        foreach (var line in Lines(sections, "libvirtvms"))
        {
            var fields = line.Split('\t');
            if (fields.Length >= 3 && Guid.TryParse(fields[0], out var uuid))
            {
                // virsh reports memory in KiB.
                var memoryKib = PositiveInt(fields.ElementAtOrDefault(6));
                guests.Add(new ScannedGuest(
                    "libvirt", $"libvirt:{uuid:D}", fields[1].Trim(), fields[2].Trim(), null, true, Macs(fields.ElementAtOrDefault(3)), Ips(fields.ElementAtOrDefault(4)))
                {
                    CpuCores = PositiveInt(fields.ElementAtOrDefault(5)),
                    MemoryMiB = memoryKib is >= 1024 ? memoryKib / 1024 : null,
                    Interfaces = HostInterfaces.ToResponse(ScannedInterfaces.OnLibvirt(
                        Macs(fields.ElementAtOrDefault(3)), fields.ElementAtOrDefault(7), fields.ElementAtOrDefault(8), fields.ElementAtOrDefault(9), bridges)),
                });
            }
        }

        if (Lines(sections, "libvirtvms").Contains("unreadable"))
        {
            notes.Add("libvirt's list of VMs couldn't be read: scan as a user in the libvirt group (or root) to see them.");
        }

        var proxmox = Lines(sections, "proxmox");
        string? Value(string key) => proxmox.Select(l => l.Split('\t', 2)).FirstOrDefault(f => f[0] == key && f.Length == 2)?[1].Trim() is { Length: > 0 } v ? v : null;
        var cluster = Value("cluster");
        var localNode = Value("node");
        // Lines are trimmed, so an empty name and MAC list leave only four fields.
        foreach (var fields in proxmox.Select(l => l.Split('\t')).Where(f => f[0] == "vm" && f.Length >= 4))
        {
            var (kind, node, id, name) = (fields[1], fields[2], fields[3], fields.ElementAtOrDefault(4)?.Trim() ?? "");
            guests.Add(new ScannedGuest(
                kind == "lxc" ? "proxmox-lxc" : "proxmox-qemu",
                $"proxmox:{cluster ?? node}/{id}",
                name.Length > 0 ? name : $"{(kind == "lxc" ? "CT" : "VM")} {id}",
                null,
                node,
                string.Equals(node, localNode, StringComparison.OrdinalIgnoreCase),
                Macs(fields.ElementAtOrDefault(5)),
                Ips(fields.ElementAtOrDefault(6)))
            {
                // VMs: cores x sockets, each 1 when not set. Containers without "cores" may use every core of the node.
                CpuCores = kind == "lxc"
                    ? PositiveInt(fields.ElementAtOrDefault(7))
                    : (PositiveInt(fields.ElementAtOrDefault(7)) ?? 1) * (PositiveInt(fields.ElementAtOrDefault(8)) ?? 1),
                MemoryMiB = PositiveInt(fields.ElementAtOrDefault(9)),
                Interfaces = HostInterfaces.ToResponse(ScannedInterfaces.OnProxmox(
                    // Another node's bridges aren't known.
                    fields.ElementAtOrDefault(10), string.Equals(node, localNode, StringComparison.OrdinalIgnoreCase) ? bridges : null)),
            });
        }

        if (proxmox.Contains("unreadable"))
        {
            notes.Add("Some Proxmox VM configurations couldn't be read: scan the node as root to see every VM and container in the cluster.");
        }

        return guests;
    }

    /// <summary>
    /// The other nodes of a Proxmox cluster ("member	name	address" lines from corosync.conf), each with
    /// the MAC address the scanned node's neighbour table has for its address. Empty outside a cluster.
    /// </summary>
    private static List<ScannedClusterNode> ParseClusterNodes(Dictionary<string, List<string>> sections, List<ScannedNeighbor> neighbors)
    {
        var proxmox = Lines(sections, "proxmox").Select(l => l.Split('	')).ToList();
        var localNode = proxmox.FirstOrDefault(f => f[0] == "node" && f.Length == 2)?[1].Trim();
        var members = proxmox.Where(f => f[0] == "member" && f.Length >= 2 && f[1].Trim().Length > 0).ToList();
        if (members.Count < 2)
        {
            return [];
        }

        var nodes = new List<ScannedClusterNode>();
        foreach (var fields in members)
        {
            var name = fields[1].Trim();
            if (string.Equals(name, localNode, StringComparison.OrdinalIgnoreCase) || nodes.Any(n => n.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var address = fields.ElementAtOrDefault(2)?.Trim() is { Length: > 0 } a ? (NetworkAddress.TryNormalizeIp(a, out var ip) ? ip : a) : null;
            var mac = address is null ? null : neighbors.FirstOrDefault(n => n.IpAddress == address)?.MacAddress;
            nodes.Add(new ScannedClusterNode(name, address, mac));
        }

        return nodes;
    }

    /// <summary>The most neighbour entries recorded, so a host with a huge table can't flood the findings.</summary>
    private const int MaxNeighbors = 512;

    private static readonly char[] Whitespace = [' ', '\t'];

    /// <summary>
    /// The host's own addresses, which shouldn't be reported as discovered neighbours: every address
    /// on its interfaces, plus the address NKeeper reached it on and NKeeper's own (both ends of the
    /// SSH connection, which the host's neighbour table always holds).
    /// </summary>
    private static HashSet<string> OwnAddresses(Dictionary<string, List<string>> sections, string? serverIp, string? clientIp)
    {
        var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var address in new[] { serverIp, clientIp })
        {
            if (address is not null)
            {
                own.Add(address);
            }
        }

        // "2: eth0    inet 10.0.0.5/24 brd 10.0.0.255 scope global eth0 ..." (inet6 for IPv6).
        foreach (var line in Lines(sections, "addresses"))
        {
            var columns = line.Split(Whitespace, StringSplitOptions.RemoveEmptyEntries);
            var index = Array.FindIndex(columns, c => c is "inet" or "inet6");
            if (index >= 0 && index + 1 < columns.Length && NormalizeIp(columns[index + 1].Split('/')[0]) is { } ip)
            {
                own.Add(ip);
            }
        }

        return own;
    }

    /// <summary>
    /// The neighbour (ARP/NDP) table: machines the host has talked to recently. Only complete entries
    /// with a real MAC are kept, deduplicated by address and without the host's own addresses; these
    /// become candidate hosts to match or add. Nothing was probed — the table was already there.
    /// </summary>
    private static List<ScannedNeighbor> ParseNeighbors(Dictionary<string, List<string>> sections, HashSet<string> own, List<string> notes)
    {
        var neighbors = new List<ScannedNeighbor>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in Lines(sections, "neighbors"))
        {
            var (ip, mac) = ParseNeighborLine(line);
            if (ip is null || mac is null || own.Contains(ip) || !seen.Add(ip))
            {
                continue;
            }

            if (neighbors.Count >= MaxNeighbors)
            {
                notes.Add($"The neighbour table had more than {MaxNeighbors} entries; only the first {MaxNeighbors} were read.");
                break;
            }

            neighbors.Add(new ScannedNeighbor(ip, mac));
        }

        return neighbors;
    }

    /// <summary>
    /// One neighbour line, from `ip neigh show` ("IP dev IF lladdr MAC STATE") or `arp -an`
    /// ("? (IP) at MAC [ether] on IF"), as (IP, MAC). Null when it has no usable unicast entry
    /// (an incomplete or failed lookup, loopback, link-local, or a multicast/broadcast address).
    /// </summary>
    internal static (string? Ip, string? Mac) ParseNeighborLine(string line)
    {
        var tokens = line.Split(Whitespace, StringSplitOptions.RemoveEmptyEntries);
        string? rawMac = null;
        for (var i = 0; i + 1 < tokens.Length; i++)
        {
            if (tokens[i] is "lladdr" or "at")
            {
                rawMac = tokens[i + 1];
            }
        }

        // arp -an wraps the IP in parentheses; ip neigh puts it first.
        var parenthesized = Array.Find(tokens, t => t.StartsWith('(') && t.EndsWith(')'));
        var rawIp = parenthesized?.Trim('(', ')') ?? (tokens.Length > 0 ? tokens[0] : null);
        if (rawIp is null || rawMac is null
            || NormalizeIp(rawIp) is not { } ip
            || !NetworkAddress.TryNormalizeMac(rawMac, out var mac) || mac == "00:00:00:00:00:00"
            || !IPAddress.TryParse(ip, out var address)
            || IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal
            || ip.StartsWith("169.254.", StringComparison.Ordinal) || IsNonUnicast(address))
        {
            return (null, null);
        }

        return (ip, mac);
    }

    /// <summary>Multicast or broadcast addresses, which aren't a single machine.</summary>
    private static bool IsNonUnicast(IPAddress address) =>
        address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? address.IsIPv6Multicast
            : address.GetAddressBytes()[0] >= 224; // 224.0.0.0 and up: multicast, reserved, and 255.255.255.255.

    /// <summary>Addresses a host could be reached on: IPv4 first, without loopback or link-local ones.</summary>
    private static List<string> Ips(string? list) =>
        [.. (list ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ip => NetworkAddress.TryNormalizeIp(ip, out var normalized) ? IPAddress.Parse(normalized) : null)
            .OfType<IPAddress>()
            .Where(ip => !IPAddress.IsLoopback(ip) && !ip.IsIPv6LinkLocal && !ip.ToString().StartsWith("169.254.", StringComparison.Ordinal))
            .OrderBy(ip => ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 0 : 1)
            .Select(ip => ip.ToString())
            .Distinct()];

    private static List<string> Macs(string? list) =>
        [.. (list ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(m => NetworkAddress.TryNormalizeMac(m, out var mac) ? mac : null)
            .OfType<string>()
            .Distinct()];

    /// <summary>The MAC address of the interface the SSH connection arrived on (or of the default route's).</summary>
    private static string? FindMac(Dictionary<string, List<string>> sections, string? serverIp, List<string> notes)
    {
        var macs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in Lines(sections, "macs"))
        {
            var parts = line.Split(' ', 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && NetworkAddress.TryNormalizeMac(parts[1], out var mac) && mac != "00:00:00:00:00:00")
            {
                macs[parts[0]] = mac;
            }
        }

        // "2: eth0    inet 10.0.0.5/24 brd 10.0.0.255 scope global eth0 ..."
        string? viaAddress = null;
        foreach (var line in Lines(sections, "addresses"))
        {
            var columns = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (columns.Length >= 4 && serverIp is not null && NormalizeIp(columns[3].Split('/')[0]) == serverIp)
            {
                viaAddress = columns[1].TrimEnd(':').Split('@')[0];
                break;
            }
        }

        // "default via 10.0.0.1 dev eth0 proto dhcp ..."
        var route = First(sections, "route")?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var devIndex = route is null ? -1 : Array.IndexOf(route, "dev");
        var viaRoute = devIndex >= 0 && devIndex + 1 < route!.Length ? route[devIndex + 1] : null;

        foreach (var candidate in new[] { viaAddress, viaRoute })
        {
            if (candidate is not null && macs.TryGetValue(candidate, out var mac))
            {
                return mac;
            }
        }

        var others = macs.Where(m => m.Key != "lo").ToList();
        if (others.Count == 1)
        {
            return others[0].Value;
        }

        notes.Add(others.Count == 0
            ? "No MAC address was found (the host doesn't expose /sys/class/net)."
            : "The host has several network interfaces and the one NKeeper reached couldn't be told apart, so no MAC address was picked.");
        return null;
    }

    private static Dictionary<string, List<string>> Sections(string output)
    {
        var sections = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string>? current = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                current = sections[line[2..].Trim()] = [];
            }
            else if (current is not null && line.Trim().Length > 0)
            {
                current.Add(line.Trim());
            }
        }

        return sections;
    }

    private static List<string> Lines(Dictionary<string, List<string>> sections, string name) =>
        sections.TryGetValue(name, out var lines) ? lines : [];

    private static string? First(Dictionary<string, List<string>> sections, string name) =>
        Lines(sections, name).FirstOrDefault() is { Length: > 0 } line ? line : null;

    /// <summary>"0.0.0.0:22", "[::]:22", "*:22", ":::22" → (address, port).</summary>
    private static (string Address, int Port)? SplitEndpoint(string endpoint)
    {
        var colon = endpoint.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(endpoint.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            return null;
        }

        return (endpoint[..colon].Trim('[', ']'), port);
    }

    private static bool IsLoopback(string address)
    {
        var host = address.Split('%')[0];
        return host == "localhost" || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
    }

    /// <summary>Plain text form, without an IPv6 zone and with IPv4-mapped addresses as IPv4.</summary>
    private static string? NormalizeIp(string value)
    {
        if (!IPAddress.TryParse(value.Split('%')[0], out var ip))
        {
            return null;
        }

        return (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
    }
}
