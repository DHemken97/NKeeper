using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using NKeeper.Api.Contracts.Inventory;
using NKeeper.Api.Ssh;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace NKeeper.Api.Inventory.Scanning;

/// <summary>
/// The outgoing connections an internal scan finds, for the dependency map. Two sources, neither of
/// which installs anything or sends anything to the network:
/// <list type="bullet">
/// <item>the host's open TCP sockets (<c>ss</c>, read by <see cref="InternalScan.Script"/>): those whose
/// local port isn't one the host listens on are ones it opened. No root needed. It catches long-lived
/// connections such as database pools, which a short capture never sees start;</item>
/// <item>a short packet capture (<see cref="Script"/>, <c>tcpdump</c> as root): only the first packet
/// of each new TCP connection (SYN without ACK), so the sender is the client, and UDP sent from a high
/// port to a well-known one (DNS, NTP, syslog, SNMP...). On a hypervisor it sees its guests' traffic
/// on their tap/veth interfaces, and each packet's source MAC says which guest sent it.</item>
/// </list>
/// Connections coming in to a host aren't recorded: they're the other host's outgoing ones.
/// </summary>
internal static class ConnectionCapture
{
    /// <summary>The longest a scan may watch for new connections.</summary>
    public const int MaxSeconds = 300;

    /// <summary>How long a scan watches when the request doesn't say.</summary>
    public const int DefaultSeconds = 20;

    /// <summary>The most distinct connections a capture reports (the busiest first).</summary>
    private const int MaxLines = 5000;

    /// <summary>The most distinct connections counted on the host, in memory (about 60 bytes each).</summary>
    internal const int MaxDistinct = 20_000;

    /// <summary>The most packets a capture reads before it ends early.</summary>
    internal const int MaxPackets = 2_000_000;

    /// <summary>How long after its time is up (or NKeeper is gone) tcpdump has to end before it's killed.</summary>
    internal const int KillAfterSeconds = 5;

    /// <summary>
    /// The part that runs as root: tcpdump ($2, with the filter $3) for $1 seconds. It must never
    /// outlive the scan, so it ends at whichever comes first: its time (<c>timeout</c>, with a KILL if
    /// it ignores being asked), <see cref="MaxPackets"/>, a signal, or the end of its input. NKeeper
    /// holds the input open while it waits, so a cancelled scan, a lost connection or a stopped NKeeper
    /// ends the capture at once. <c>ulimit -f 0</c>: the kernel refuses it any file.
    /// </summary>
    private static readonly string Watch = $$"""
        ulimit -f 0
        c=''
        trap 'kill "$c" 2>/dev/null; exit 1' TERM HUP INT
        exec 3<&0
        timeout -k {{KillAfterSeconds}} "$1" "$2" -i any -nn -q -t -e -l -s 128 -c {{MaxPackets}} "$3" 2>/dev/null </dev/null 3<&- &
        c=$!
        ( while read -r x; do :; done; kill "$c" ) <&3 >/dev/null 2>&1 &
        w=$!
        exec 3<&-
        wait "$c"; r=$?
        kill "$w" 2>/dev/null
        [ "$r" != 0 ] || echo '@@full'
        """;

    private const string Filter =
        "ip and ((tcp[tcpflags] & (tcp-syn|tcp-ack) = tcp-syn) or (udp and udp dst portrange 1-1023 and not udp src portrange 1-1023))";

    /// <summary>
    /// The capture script: tcpdump on every interface for <paramref name="seconds"/>, reduced on the
    /// host to one counted line per (source MAC, source IP, destination IP, port, protocol), so only a
    /// summary crosses SSH. The snapshot length keeps only headers: no application data is read.
    /// The counting is done in memory, for at most <see cref="MaxDistinct"/> connections, and never with
    /// <c>sort</c>: that keeps every packet's line in the host's temporary folder until the capture
    /// ends, which has filled a host's disk. Nothing here may write a file (<c>ulimit -f 0</c>).
    /// Its input must stay open until it ends (see <see cref="Watch"/>).
    /// Prints "@@missing" without tcpdump, "@@noroot" without root, and "@@capture" before the lines.
    /// </summary>
    public static string Script(int seconds) => "exec sh -c " + SshScript.Quote($$"""
        d={{Math.Clamp(seconds, 1, MaxSeconds)}}
        p=''; [ "$(id -u)" = 0 ] || p='sudo -n'
        t=$(command -v tcpdump 2>/dev/null)
        for c in /usr/sbin/tcpdump /usr/bin/tcpdump /sbin/tcpdump; do [ -n "$t" ] || { [ -x "$c" ] && t=$c; }; done
        [ -n "$t" ] || { echo '@@missing'; exit 0; }
        timeout -k 1 5 true 2>/dev/null || { echo '@@notimeout'; exit 0; }
        $p true 2>/dev/null </dev/null || { echo '@@noroot'; exit 0; }
        echo '@@capture'
        $p sh -c {{SshScript.Quote(Watch)}} nkeeper-capture "$d" "$t" '{{Filter}}' | (
          ulimit -f 0
          sed -E -n -e '/^@@/p' -e 's/^(.* )?([0-9a-f:]{17})( .*)? ([0-9]+(\.[0-9]+){3})\.[0-9]+ > ([0-9]+(\.[0-9]+){3})\.([0-9]+): (tcp|UDP).*$/\2 \4 \6 \8 \9/p' \
          | awk '/^@@/ { print; next } $0 in n { n[$0]++; next } k < {{MaxDistinct}} { n[$0] = 1; k++; next } { more = 1 }
              END { for (l in n) print n[l], l; if (more) print "@@full" }'
        )
        echo '@@end'
        """);

    /// <summary>One line of the capture's summary: how many packets, from which MAC and address, to where.</summary>
    internal sealed record Seen(int Packets, string SourceMac, string SourceAddress, string TargetAddress, int Port, string Transport);

    private static readonly Regex SeenLine = new(
        @"^\s*(\d+)\s+([0-9a-f]{2}(?::[0-9a-f]{2}){5})\s+(\d+\.\d+\.\d+\.\d+)\s+(\d+\.\d+\.\d+\.\d+)\s+(\d+)\s+(tcp|UDP)\s*$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    /// <summary>The capture script's output: its lines, or why there are none.</summary>
    internal static (List<Seen> Seen, string? Problem) ParseCapture(string output, string? sudoProblem = null)
    {
        var lines = output.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (lines.Contains("@@missing"))
        {
            return ([], "New connections weren't watched for: tcpdump isn't installed on this host (on Debian and Proxmox: apt install tcpdump). Only connections open during the scan were recorded.");
        }

        if (lines.Contains("@@notimeout"))
        {
            return ([], "New connections weren't watched for: the host has no timeout command (coreutils). Only connections open during the scan were recorded.");
        }

        if (lines.Contains("@@noroot"))
        {
            return ([], $"New connections weren't watched for: tcpdump needs root. To record them, {SudoAccess.Ways}.{sudoProblem} Only connections open during the scan were recorded.");
        }

        var start = lines.IndexOf("@@capture");
        if (start < 0)
        {
            return ([], "New connections weren't watched for: the capture didn't start. Only connections open during the scan were recorded.");
        }

        var seen = new List<Seen>();
        foreach (var line in lines.Skip(start + 1))
        {
            var match = SeenLine.Match(line);
            if (match.Success
                && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var packets)
                && int.TryParse(match.Groups[5].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535
                && NetworkAddress.TryNormalizeMac(match.Groups[2].Value, out var mac))
            {
                seen.Add(new Seen(packets, mac, match.Groups[3].Value, match.Groups[4].Value, port, match.Groups[6].Value.ToLowerInvariant()));
            }
        }

        // The host doesn't sort: the busiest are picked here.
        seen = [.. seen.OrderByDescending(s => s.Packets).Take(MaxLines)];
        return (seen, !lines.Contains("@@end") ? "The capture of new connections ended early; what it saw so far was recorded."
            : lines.Contains("@@full") ? "This host has too much traffic to record every new connection: the capture stopped at its limit, and what it saw until then was recorded."
            : null);
    }

    /// <summary>
    /// The capture's connections, each attributed to whoever sent it: a guest of the scanned hypervisor
    /// when the source MAC is one of its MACs, else the scanned host when the source address is its own.
    /// Anything else (a reply to someone else's connection, traffic just passing through) is left out.
    /// </summary>
    internal static List<ScannedConnection> Attribute(IEnumerable<Seen> seen, IReadOnlySet<string> ownAddresses, IEnumerable<ScannedGuest> guests)
    {
        var guestByMac = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var guest in guests)
        {
            foreach (var mac in guest.MacAddresses)
            {
                guestByMac.TryAdd(mac, guest.VirtualMachineId);
            }
        }

        var connections = new List<ScannedConnection>();
        foreach (var s in seen)
        {
            string? vmId;
            if (guestByMac.TryGetValue(s.SourceMac, out var guest))
            {
                vmId = guest;
            }
            else if (ownAddresses.Contains(s.SourceAddress))
            {
                vmId = null;
            }
            else
            {
                continue;
            }

            // A guest talking to its own address, or the host to one of its own, isn't a dependency.
            if (IsWorthKeeping(s.TargetAddress) && !(vmId is null && ownAddresses.Contains(s.TargetAddress)) && s.TargetAddress != s.SourceAddress)
            {
                connections.Add(new ScannedConnection(vmId, s.TargetAddress, s.Port, s.Transport, "capture", ScanPorts.ServiceName(s.Port, s.Transport)));
            }
        }

        return Distinct(connections);
    }

    /// <summary>
    /// The host's open TCP connections that it opened: <c>ss -Htn state established</c> ("Recv-Q Send-Q
    /// local peer") or <c>netstat -tn</c> ("tcp Recv-Q Send-Q local foreign ESTABLISHED"). A connection
    /// whose local port is one the host listens on came in to it, and is left out.
    /// </summary>
    internal static List<ScannedConnection> FromSockets(IEnumerable<string> lines, IReadOnlySet<int> listeningPorts, IReadOnlySet<string> ownAddresses)
    {
        var connections = new List<ScannedConnection>();
        foreach (var line in lines)
        {
            var endpoints = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
                .Select(Endpoint)
                .OfType<(string Address, int Port)>()
                .Take(2)
                .ToList();
            if (endpoints.Count < 2)
            {
                continue;
            }

            var (local, peer) = (endpoints[0], endpoints[1]);
            if (!listeningPorts.Contains(local.Port) && IsWorthKeeping(peer.Address) && !ownAddresses.Contains(peer.Address))
            {
                connections.Add(new ScannedConnection(null, peer.Address, peer.Port, "tcp", "socket", ScanPorts.ServiceName(peer.Port, "tcp")));
            }
        }

        return Distinct(connections);
    }

    /// <summary>One per source, address, port and transport; a capture's sighting wins over a socket's.</summary>
    internal static List<ScannedConnection> Distinct(IEnumerable<ScannedConnection> connections) =>
        [.. connections
            .GroupBy(c => (c.VirtualMachineId, c.TargetAddress, c.Port, c.Transport))
            .Select(g => g.OrderBy(c => c.Method == "capture" ? 0 : 1).First())
            .OrderBy(c => c.VirtualMachineId, StringComparer.Ordinal).ThenBy(c => c.TargetAddress, StringComparer.Ordinal).ThenBy(c => c.Port)];

    /// <summary>"10.0.0.5:5432", "[::ffff:10.0.0.5]:5432" or "::ffff:10.0.0.5:5432" → (address, port), IPv4-mapped addresses as IPv4.</summary>
    private static (string Address, int Port)? Endpoint(string token)
    {
        var colon = token.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(token.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            return null;
        }

        var host = token[..colon].Trim('[', ']').Split('%')[0];
        if (!IPAddress.TryParse(host, out var ip))
        {
            return null;
        }

        return ((ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString(), port);
    }

    /// <summary>A single machine's address: not loopback, link-local, multicast, broadcast or unspecified.</summary>
    internal static bool IsWorthKeeping(string address)
    {
        if (!IPAddress.TryParse(address, out var ip) || IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            return false;
        }

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return !ip.IsIPv6LinkLocal && !ip.IsIPv6Multicast;
        }

        var bytes = ip.GetAddressBytes();
        return bytes[0] is not (0 or >= 224) && !(bytes[0] == 169 && bytes[1] == 254) && bytes[3] != 255;
    }

    /// <summary>Runs the capture on an already connected host, as root where the login can get it.</summary>
    public static async Task<(List<Seen> Seen, string? Problem)> RunAsync(SshClient client, int seconds, CancellationToken cancellationToken)
    {
        using var command = await HostCommand.CreateAsync(client, Script(seconds), cancellationToken);
        command.CommandTimeout = TimeSpan.FromSeconds(Math.Clamp(seconds, 1, MaxSeconds) + 60);
        try
        {
            // The capture runs while its input is open: however this ends, closing it stops tcpdump on the host.
            var (running, input) = await command.StartAsync(cancellationToken);
            await using (input)
            {
                await running;
            }
        }
        catch (SshOperationTimeoutException)
        {
            return ([], "The capture of new connections didn't finish in time; only connections open during the scan were recorded.");
        }

        return ParseCapture(command.Result, SudoAccess.Tried(client));
    }
}
