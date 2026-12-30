using NKeeper.Api.Connections;

namespace NKeeper.Api.Tests;

/// <summary>The connection monitor's reading of ss, and closing a connection (no servers).</summary>
public sealed class ConnectionMonitorTests
{
    private const string Output = """
        @@users
        0 root
        999 postgres
        1000 dana
        @@ss
        tcp   LISTEN 0      128          0.0.0.0:22         0.0.0.0:*     users:(("sshd",pid=700,fd=3)) ino:1 sk:1 <->
        tcp   LISTEN 0      200        127.0.0.1:5432       0.0.0.0:*     users:(("postgres",pid=800,fd=5)) uid:999 ino:2 sk:2 <->
        tcp   LISTEN 0      4096            [::]:443           [::]:*     users:(("nginx",pid=900,fd=6),("nginx",pid=901,fd=6)) ino:3 sk:3 <->
        udp   UNCONN 0      0            0.0.0.0:123        0.0.0.0:*     users:(("chronyd",pid=650,fd=5)) uid:0 ino:4 sk:4 <->
        tcp   ESTAB  0      36         10.0.0.30:22        10.0.0.9:51234 users:(("sshd",pid=1234,fd=4),("sshd",pid=1200,fd=4)) ino:5 sk:5 <->
        tcp   ESTAB  0      0          10.0.0.30:40112    10.0.2.9:5432   users:(("java",pid=2222,fd=88)) uid:1000 ino:6 sk:6 <->
        tcp   ESTAB  12     0    [::ffff:10.0.0.30]:443  [::ffff:203.0.113.7]:60001 users:(("nginx",pid=901,fd=9)) ino:7 sk:7 <->
        tcp   TIME-WAIT 0   0          10.0.0.30:40100    10.0.2.9:5432
        tcp   SYN-SENT 0    1          10.0.0.30:40200    192.0.2.50:443  users:(("curl",pid=3333,fd=5)) uid:1000 ino:8 sk:8 <->
        udp   ESTAB  0      0          10.0.0.30:53111    10.0.0.53:53    users:(("systemd-resolve",pid=500,fd=12)) uid:101 ino:9 sk:9 <->
        tcp   ESTAB  0      0          127.0.0.1:5432     127.0.0.1:41000 users:(("postgres",pid=4444,fd=9)) uid:999 ino:10 sk:10 <->
        @@end
        """;

    private static readonly DateTimeOffset Start = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_reading_lists_connections_with_their_programs_owners_and_direction()
    {
        var reading = ConnectionMonitor.ParseReading(Output);
        Assert.True(reading.Root);
        Assert.Null(reading.Problem);
        Assert.Equal(4, reading.Sockets.Count(s => s.Listening));

        var connections = ConnectionMonitor.Connections(reading, reading.Users!, new Dictionary<string, DateTimeOffset>(), Start, Start);
        Assert.Equal(7, connections.Count);

        var ssh = connections.Single(c => c.LocalPort == 22);
        Assert.Equal(("in", "SSH", "10.0.0.9", 51234), (ssh.Direction, ssh.Service, ssh.RemoteAddress, ssh.RemotePort));
        Assert.Equal([new MonitoredProcess("sshd", 1234), new MonitoredProcess("sshd", 1200)], ssh.Processes);
        Assert.Equal(36, ssh.SendQueue);

        var java = connections.Single(c => c.RemotePort == 5432 && c.State == "ESTAB");
        Assert.Equal(("out", "PostgreSQL", "dana"), (java.Direction, java.Service, java.User));
        Assert.True(java.OpenAtStart);

        // An IPv4-mapped address is shown as IPv4; nginx listens on [::]:443, so it came in.
        var web = connections.Single(c => c.LocalPort == 443);
        Assert.Equal(("in", "10.0.0.30", "203.0.113.7", 12), (web.Direction, web.LocalAddress, web.RemoteAddress, web.ReceiveQueue));

        Assert.Empty(connections.Single(c => c.State == "TIME-WAIT").Processes);
        Assert.Equal("out", connections.Single(c => c.State == "SYN-SENT").Direction);
        var dns = connections.Single(c => c.Protocol == "udp");
        Assert.Equal(("out", "DNS", "101"), (dns.Direction, dns.Service, dns.User));
        // Postgres listens on 127.0.0.1:5432 only: a local client's connection to it came in.
        Assert.Equal("in", connections.Single(c => c.RemotePort == 41000).Direction);
    }

    [Fact]
    public void First_seen_times_carry_over_and_forget_what_closed()
    {
        var firstSeen = new Dictionary<string, DateTimeOffset>();
        var reading = ConnectionMonitor.ParseReading(Output);
        ConnectionMonitor.Connections(reading, reading.Users!, firstSeen, Start, Start);

        var later = Start.AddSeconds(5);
        var fewer = ConnectionMonitor.ParseReading(Output.Replace("tcp   SYN-SENT", "#", StringComparison.Ordinal)
            + "\n@@ss\ntcp   ESTAB  0 0 10.0.0.30:40300 10.0.2.9:5432 users:((\"java\",pid=2222,fd=90)) uid:1000\n@@end");
        var connections = ConnectionMonitor.Connections(fewer, reading.Users!, firstSeen, Start, later);

        Assert.Equal(Start, connections.Single(c => c.LocalPort == 22).FirstSeenUtc);
        var opened = connections.Single(c => c.LocalPort == 40300);
        Assert.Equal(later, opened.FirstSeenUtc);
        Assert.False(opened.OpenAtStart);
        Assert.DoesNotContain(firstSeen.Keys, k => k.Contains("192.0.2.50", StringComparison.Ordinal));
    }

    [Fact]
    public void Without_root_or_ss_it_says_so()
    {
        Assert.False(ConnectionMonitor.ParseReading("@@noroot\n@@ss\n@@end").Root);
        Assert.Contains("isn't installed", ConnectionMonitor.ParseReading("@@noss").Problem, StringComparison.Ordinal);
        Assert.Contains("cut short", ConnectionMonitor.ParseReading("@@ss\n").Problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("10.0.0.5:22", "10.0.0.5", 22)]
    [InlineData("10.0.0.5%eth0:22", "10.0.0.5", 22)]
    [InlineData("[fe80::1%eth0]:22", "fe80::1", 22)]
    [InlineData("[::ffff:10.0.0.5]:443", "10.0.0.5", 443)]
    [InlineData("*:53", "*", 53)]
    [InlineData("0.0.0.0:*", "0.0.0.0", 0)]
    public void Endpoints_are_read(string token, string address, int port) =>
        Assert.Equal((address, port), ConnectionMonitor.Endpoint(token));

    [Fact]
    public void Closing_uses_the_listed_addresses_and_reports_what_happened()
    {
        var reading = ConnectionMonitor.ParseReading(Output);
        var connections = ConnectionMonitor.Connections(reading, reading.Users!, new Dictionary<string, DateTimeOffset>(), Start, Start);
        var java = connections.Single(c => c.LocalPort == 40112);
        var web = connections.Single(c => c.LocalPort == 443);

        Assert.Contains("-K -Htn state all src 10.0.0.30 sport = :40112 dst 10.0.2.9 dport = :5432", ConnectionMonitor.CloseScript(java), StringComparison.Ordinal);
        Assert.True(ConnectionMonitor.CanClose(java));
        Assert.False(ConnectionMonitor.CanClose(connections.Single(c => c.State == "TIME-WAIT")));
        Assert.False(ConnectionMonitor.CanClose(connections.Single(c => c.Protocol == "udp")));

        Assert.True(ConnectionMonitor.ParseClose("ESTAB 0 0 10.0.0.30:40112 10.0.2.9:5432\n@@exit 0", java).Closed);
        Assert.Contains("wasn't open any more", ConnectionMonitor.ParseClose("@@exit 0", java).Message, StringComparison.Ordinal);
        Assert.Contains("CONFIG_INET_DIAG_DESTROY", ConnectionMonitor.ParseClose("SOCK_DESTROY answers: Operation not supported\n@@exit 0", web).Message, StringComparison.Ordinal);
        Assert.Contains("needs root", ConnectionMonitor.ParseClose("@@noroot", java).Message, StringComparison.Ordinal);
    }
}
