using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using NKeeper.Api.Inventory.Scanning;
using NKeeper.Api.Ssh;

namespace NKeeper.Api.Connections;

/// <summary>A program that has a connection open (from <c>ss -p</c>).</summary>
public sealed record MonitoredProcess(string Name, int Pid);

/// <summary>
/// An open connection on the monitored host, as <c>ss</c> lists it.
/// </summary>
/// <param name="Id">Stable across refreshes: protocol, local and remote endpoint.</param>
/// <param name="Protocol">"tcp" or "udp".</param>
/// <param name="State">As ss names it: ESTAB, SYN-SENT, TIME-WAIT, CLOSE-WAIT…</param>
/// <param name="Direction">"in" when it came in to a port the host listens on, else "out".</param>
/// <param name="Service">The server side's well-known port name, when it has one.</param>
/// <param name="Processes">The programs holding it; empty when ss can't say (another user's, without root; or TIME-WAIT).</param>
/// <param name="User">The local account that owns it, when ss says.</param>
/// <param name="FirstSeenUtc">When the monitor first saw it.</param>
/// <param name="OpenAtStart">It was already open when the monitor started, so it's older than <paramref name="FirstSeenUtc"/>.</param>
public sealed record MonitoredConnection(
    string Id,
    string Protocol,
    string State,
    string Direction,
    string LocalAddress,
    int LocalPort,
    string RemoteAddress,
    int RemotePort,
    string? Service,
    int ReceiveQueue,
    int SendQueue,
    IReadOnlyList<MonitoredProcess> Processes,
    string? User,
    DateTimeOffset FirstSeenUtc,
    bool OpenAtStart);

/// <summary>
/// Lists a Linux host's open connections with <c>ss</c> (as root where the login can be, so every
/// connection's program shows), and closes one with <c>ss -K</c>. Nothing is installed or left running.
/// </summary>
internal static partial class ConnectionMonitor
{
    /// <summary>The fewest seconds between automatic refreshes.</summary>
    public const int MinIntervalSeconds = 2;

    public const int DefaultIntervalSeconds = 5;

    /// <summary>The most connections sent to the browser at once (busiest hosts).</summary>
    public const int MaxConnections = 5000;

    /// <summary>Finds ss (in /usr/sbin on some distributions, which a plain login's PATH lacks) and root.</summary>
    private const string Prelude = """
        p=''; [ "$(id -u)" = 0 ] || { sudo -n true 2>/dev/null && p='sudo -n'; }
        s=$(command -v ss 2>/dev/null)
        for c in /usr/sbin/ss /usr/bin/ss /sbin/ss /bin/ss; do [ -n "$s" ] || { [ -x "$c" ] && s=$c; }; done
        [ -n "$s" ] || { echo '@@noss'; exit 0; }
        """;

    /// <summary>
    /// One reading: whether it runs as root, the local accounts (the first time, to name connections'
    /// owners), then every TCP and UDP socket with its program and owner (<c>ss -Htuanpe</c>).
    /// </summary>
    public static string Script(bool withUsers) => Prelude + "\n" + $$"""
        [ "$(id -u)" = 0 ] || [ -n "$p" ] || echo '@@noroot'
        {{(withUsers ? "echo '@@users'; awk -F: '{print $3\" \"$1}' /etc/passwd 2>/dev/null" : string.Empty)}}
        echo '@@ss'
        $p "$s" -Htuanpe 2>&1
        echo '@@end'
        """;

    /// <summary>What a reading found.</summary>
    internal sealed record Reading(IReadOnlyList<Socket> Sockets, bool Root, IReadOnlyDictionary<int, string>? Users, string? Problem);

    /// <summary>One line of ss: a connection, or a socket listening (TCP LISTEN, UDP UNCONN).</summary>
    internal sealed record Socket(
        string Protocol, string State, int ReceiveQueue, int SendQueue, string LocalAddress, int LocalPort, string RemoteAddress, int RemotePort,
        IReadOnlyList<MonitoredProcess> Processes, int? Uid)
    {
        public bool Listening => State is "LISTEN" or "UNCONN";
    }

    [GeneratedRegex("""\("((?:[^"\\]|\\.)*)",pid=(\d+),fd=\d+\)""")]
    private static partial Regex ProcessPattern();

    [GeneratedRegex(@"\buid:(\d+)\b")]
    private static partial Regex UidPattern();

    public static Reading ParseReading(string output)
    {
        var lines = output.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (lines.Contains("@@noss"))
        {
            return new Reading([], false, null, "ss isn't installed on this host (it's part of iproute2: on Debian and Ubuntu apt install iproute2, on RHEL dnf install iproute).");
        }

        Dictionary<int, string>? users = null;
        var sockets = new List<Socket>();
        string? problem = null;
        var section = string.Empty;
        foreach (var line in lines)
        {
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                section = line;
                if (line == "@@users")
                {
                    users = [];
                }

                continue;
            }

            if (section == "@@users" && users is not null)
            {
                var space = line.IndexOf(' ', StringComparison.Ordinal);
                if (space > 0 && int.TryParse(line.AsSpan(0, space), NumberStyles.None, CultureInfo.InvariantCulture, out var uid))
                {
                    users.TryAdd(uid, line[(space + 1)..].Trim());
                }
            }
            else if (section == "@@ss" && line.Length > 0)
            {
                if (ParseSocket(line) is { } socket)
                {
                    sockets.Add(socket);
                }
                else if (line.Contains("ss:", StringComparison.Ordinal) || line.Contains("Cannot", StringComparison.OrdinalIgnoreCase))
                {
                    problem ??= line.Trim();
                }
            }
        }

        if (!lines.Contains("@@end"))
        {
            problem ??= "The list of connections was cut short.";
        }

        return new Reading(sockets, !lines.Contains("@@noroot"), users, problem);
    }

    /// <summary>"tcp ESTAB 0 0 10.0.0.30:22 10.0.0.9:51234 users:(("sshd",pid=812,fd=4)) uid:0 ino:… sk:…".</summary>
    internal static Socket? ParseSocket(string line)
    {
        var tokens = line.Split([' ', '\t'], 7, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 6 || tokens[0] is not ("tcp" or "udp")
            || !int.TryParse(tokens[2], NumberStyles.None, CultureInfo.InvariantCulture, out var receive)
            || !int.TryParse(tokens[3], NumberStyles.None, CultureInfo.InvariantCulture, out var send)
            || Endpoint(tokens[4]) is not { } local
            || Endpoint(tokens[5]) is not { } remote)
        {
            return null;
        }

        var rest = tokens.Length > 6 ? tokens[6] : string.Empty;
        var processes = ProcessPattern().Matches(rest)
            .Select(m => new MonitoredProcess(Regex.Unescape(m.Groups[1].Value), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)))
            .Distinct()
            .ToList();
        var uid = UidPattern().Match(rest) is { Success: true } u && int.TryParse(u.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : (int?)null;
        return new Socket(tokens[0], tokens[1], receive, send, local.Address, local.Port, remote.Address, remote.Port, processes, uid);
    }

    /// <summary>"10.0.0.5:22", "[::ffff:10.0.0.5]:22", "10.0.0.5%eth0:22", "[fe80::1%eth0]:22", "*:22", "0.0.0.0:*" → address and port (0 for *).</summary>
    internal static (string Address, int Port)? Endpoint(string token)
    {
        var colon = token.LastIndexOf(':');
        if (colon <= 0)
        {
            return null;
        }

        var portText = token[(colon + 1)..];
        var port = 0;
        if (portText != "*" && (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port > 65535))
        {
            return null;
        }

        var host = token[..colon].Trim('[', ']').Split('%')[0];
        if (host == "*")
        {
            return ("*", port);
        }

        if (!IPAddress.TryParse(host, out var ip))
        {
            return null;
        }

        return ((ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString(), port);
    }

    private static bool IsWildcard(string address) => address is "*" or "0.0.0.0" or "::";

    /// <summary>
    /// The connections in a reading (not the listening sockets), each "in" when its local port is one the
    /// host listens on (on that address or all of them), else "out"; first-seen times carried over (those first seen at
    /// <paramref name="startedAt"/>, the first reading, were already open).
    /// </summary>
    public static List<MonitoredConnection> Connections(
        Reading reading, IReadOnlyDictionary<int, string> users, IDictionary<string, DateTimeOffset> firstSeen, DateTimeOffset startedAt, DateTimeOffset now)
    {
        var listening = reading.Sockets.Where(s => s.Listening)
            .Select(s => (s.Protocol, s.LocalPort, s.LocalAddress))
            .ToHashSet();
        bool Listens(Socket s) =>
            listening.Contains((s.Protocol, s.LocalPort, s.LocalAddress))
            || listening.Any(l => l.Protocol == s.Protocol && l.LocalPort == s.LocalPort && IsWildcard(l.LocalAddress));

        var connections = new List<MonitoredConnection>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in reading.Sockets.Where(s => !s.Listening && s.RemotePort != 0))
        {
            var id = $"{s.Protocol} {s.LocalAddress}:{s.LocalPort} {s.RemoteAddress}:{s.RemotePort}";
            if (!seen.Add(id))
            {
                continue;
            }

            var incoming = s.State == "SYN-RECV" || Listens(s);
            if (!firstSeen.TryGetValue(id, out var first))
            {
                firstSeen[id] = first = now;
            }

            connections.Add(new MonitoredConnection(
                id,
                s.Protocol,
                s.State,
                incoming ? "in" : "out",
                s.LocalAddress,
                s.LocalPort,
                s.RemoteAddress,
                s.RemotePort,
                ScanPorts.ServiceName(incoming ? s.LocalPort : s.RemotePort, s.Protocol),
                s.ReceiveQueue,
                s.SendQueue,
                s.Processes,
                s.Uid is { } uid ? users.GetValueOrDefault(uid) ?? uid.ToString(CultureInfo.InvariantCulture) : null,
                first,
                first == startedAt));
        }

        // Forget what closed, so a connection that comes back later starts afresh.
        foreach (var gone in firstSeen.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            firstSeen.Remove(gone);
        }

        return [.. connections.Take(MaxConnections)];
    }

    /// <summary>Whether a connection can be closed: an open TCP one (not listening, nor already closing).</summary>
    public static bool CanClose(MonitoredConnection connection) =>
        connection.Protocol == "tcp" && connection.State is not ("TIME-WAIT" or "CLOSED" or "LISTEN");

    /// <summary>
    /// Closes one TCP connection with <c>ss -K</c>, as root: the kernel resets it, and both programs see it
    /// drop. Addresses and ports come from ss's own listing, re-parsed, never from the browser.
    /// Prints the sockets it closed, then "@@exit" and ss's exit status.
    /// </summary>
    public static string CloseScript(MonitoredConnection connection)
    {
        static string Address(string address) => IPAddress.Parse(address).AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{address}]" : address;
        var local = Address(connection.LocalAddress);
        var remote = Address(connection.RemoteAddress);
        return Prelude + "\n" + $$"""
            [ "$(id -u)" = 0 ] || [ -n "$p" ] || { echo '@@noroot'; exit 0; }
            $p "$s" -K -Htn state all src {{local}} sport = :{{connection.LocalPort}} dst {{remote}} dport = :{{connection.RemotePort}} 2>&1
            echo "@@exit $?"
            """;
    }

    /// <summary>Whether ss closed it, or why not.</summary>
    public static (bool Closed, string Message) ParseClose(string output, MonitoredConnection connection)
    {
        var lines = output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var name = $"{connection.LocalAddress}:{connection.LocalPort} ↔ {connection.RemoteAddress}:{connection.RemotePort}";
        if (lines.Contains("@@noss"))
        {
            return (false, "ss isn't installed on this host.");
        }

        if (lines.Contains("@@noroot"))
        {
            return (false, $"Closing a connection needs root. {SudoAccess.Ways}.");
        }

        var exit = lines.FirstOrDefault(l => l.StartsWith("@@exit ", StringComparison.Ordinal));
        var printed = lines.Where(l => !l.StartsWith("@@", StringComparison.Ordinal)).ToList();
        if (printed.Any(l => l.Contains("Operation not supported", StringComparison.OrdinalIgnoreCase) || l.Contains("SOCK_DESTROY", StringComparison.Ordinal)))
        {
            return (false, "This host's kernel can't close connections from outside the program (it lacks CONFIG_INET_DIAG_DESTROY).");
        }

        if (printed.Any(l => l.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase)))
        {
            return (false, "The host refused: closing a connection needs root.");
        }

        if (exit != "@@exit 0")
        {
            return (false, printed.FirstOrDefault() ?? $"ss couldn't close {name}.");
        }

        // ss prints each socket it closed (without its protocol column, as only TCP was asked for).
        return printed.Count > 0
            ? (true, $"Closed {name}.")
            : (false, $"{name} wasn't open any more, so nothing was closed.");
    }
}
