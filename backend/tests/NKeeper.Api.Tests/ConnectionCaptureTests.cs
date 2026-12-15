using NKeeper.Api.Contracts.Inventory;
using NKeeper.Api.Inventory.Scanning;

namespace NKeeper.Api.Tests;

/// <summary>
/// The dependency map's connections: open sockets the host opened, the packet capture's summary, and
/// telling which guest (or the host itself) made each connection. Pure parsing: no servers needed.
/// </summary>
public sealed class ConnectionCaptureTests
{
    private static readonly HashSet<string> Own = ["10.1.1.2", "fe80::1"];

    [Fact]
    public void Sockets_keep_only_connections_the_host_opened()
    {
        string[] lines =
        [
            "0 0 10.1.1.2:22 10.9.9.9:51234",                         // NKeeper's own SSH login: incoming
            "0 0 10.1.1.2:43210 10.1.2.9:5432",                       // to PostgreSQL: outgoing
            "0 0 [::ffff:10.1.1.2]:43300 [::ffff:10.1.2.10]:1521",    // IPv4-mapped
            "0 0 127.0.0.1:50000 127.0.0.1:6379 users:((\"app\",pid=1,fd=3))", // loopback
            "tcp 0 0 10.1.1.2:43211 10.1.2.9:5432 ESTABLISHED",       // netstat, same destination
            "0 0 10.1.1.2:43212 10.1.1.2:8080",                       // to itself
        ];

        var connections = ConnectionCapture.FromSockets(lines, new HashSet<int> { 22, 8080 }, Own);

        Assert.Equal(
            [("10.1.2.10", 1521, "Oracle"), ("10.1.2.9", 5432, "PostgreSQL")],
            connections.Select(c => (c.TargetAddress, c.Port, c.Service)));
        Assert.All(connections, c => Assert.Equal(("tcp", "socket", (string?)null), (c.Transport, c.Method, c.VirtualMachineId)));
    }

    [Fact]
    public void Capture_summary_is_parsed()
    {
        const string output = """
            @@capture
                 42 bc:24:11:2d:3c:4e 10.1.1.5 10.1.2.9 5432 tcp
                  3 BC:24:11:00:00:01 10.1.1.6 10.1.1.53 53 UDP
            garbage line
            @@end
            """;

        var (seen, problem) = ConnectionCapture.ParseCapture(output);

        Assert.Null(problem);
        Assert.Equal(
            [
                new ConnectionCapture.Seen(42, "BC:24:11:2D:3C:4E", "10.1.1.5", "10.1.2.9", 5432, "tcp"),
                new ConnectionCapture.Seen(3, "BC:24:11:00:00:01", "10.1.1.6", "10.1.1.53", 53, "udp"),
            ],
            seen);
    }

    [Theory]
    [InlineData("@@missing", "tcpdump isn't installed")]
    [InlineData("@@noroot", "tcpdump needs root")]
    [InlineData("@@notimeout", "no timeout command")]
    [InlineData("", "didn't start")]
    [InlineData("@@capture\n 1 bc:24:11:2d:3c:4e 10.1.1.5 10.1.2.9 22 tcp", "ended early")]
    public void Capture_problems_are_explained(string output, string expected)
    {
        var (_, problem) = ConnectionCapture.ParseCapture(output);

        Assert.Contains(expected, problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Captured_connections_belong_to_the_guest_by_its_mac_or_to_the_host_by_its_address()
    {
        ScannedGuest[] guests =
        [
            new("proxmox-qemu", "proxmox:lab/105", "app01", null, "pve1", true, ["bc:24:11:2d:3c:4e"], []),
        ];
        ConnectionCapture.Seen[] seen =
        [
            new(42, "bc:24:11:2d:3c:4e", "10.1.1.5", "10.1.2.9", 5432, "tcp"),    // app01 to the database
            new(1, "bc:24:11:2d:3c:4e", "10.1.1.5", "10.1.1.255", 137, "udp"),    // broadcast: left out
            new(5, "aa:aa:aa:aa:aa:aa", "10.1.1.2", "10.1.1.53", 53, "udp"),      // the node itself, to DNS
            new(9, "00:11:22:33:44:55", "10.7.7.7", "10.1.1.5", 443, "tcp"),      // someone else's connection to app01
            new(2, "aa:aa:aa:aa:aa:aa", "10.1.1.2", "224.0.0.251", 5353, "udp"),  // multicast: left out
        ];

        var connections = ConnectionCapture.Attribute(seen, Own, guests);

        Assert.Equal(
            [(null, "10.1.1.53", 53, "udp", "DNS"), ("proxmox:lab/105", "10.1.2.9", 5432, "tcp", "PostgreSQL")],
            connections.Select(c => (c.VirtualMachineId, c.TargetAddress, c.Port, c.Transport, c.Service)));
        Assert.All(connections, c => Assert.Equal("capture", c.Method));
    }

    [Fact]
    public void A_connection_seen_both_ways_is_kept_once_as_captured()
    {
        var socket = new ScannedConnection(null, "10.1.2.9", 5432, "tcp", "socket", "PostgreSQL");
        var captured = socket with { Method = "capture" };

        var merged = ConnectionCapture.Distinct([socket, captured]);

        Assert.Equal([captured], merged);
    }

    [Fact]
    public void Capture_script_clamps_its_duration_and_only_reads_headers()
    {
        var script = ConnectionCapture.Script(10_000);

        Assert.Contains($"d={ConnectionCapture.MaxSeconds}", script, StringComparison.Ordinal);
        Assert.Contains("-s 128", script, StringComparison.Ordinal);
        Assert.Contains("tcp-syn|tcp-ack) = tcp-syn", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("10.1.2.9", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("239.1.1.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("2001:db8::1", true)]
    [InlineData("fe80::1", false)]
    public void Only_single_machines_are_destinations(string address, bool expected) =>
        Assert.Equal(expected, ConnectionCapture.IsWorthKeeping(address));
}
