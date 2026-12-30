using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using NKeeper.Api.Contracts.Inventory;
using NKeeper.Api.Inventory;
using NKeeper.Api.Inventory.Scanning;
using NKeeper.Api.RemoteSessions;
using NKeeper.Api.Tests.Infrastructure;
using NKeeper.Infrastructure.Inventory;

namespace NKeeper.Api.Tests;

/// <summary>
/// Inventory scans: the internal scan's output parsing, an internal scan of a real SSH server (Alpine,
/// with busybox tools), and an external scan of that server's published port.
/// </summary>
public sealed class HostScanTests(PostgresServerFixture postgres, SshServerFixture ssh) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private NKeeperApiFactory _factory = null!;
    private HttpClient _client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = new NKeeperApiFactory(await postgres.CreateDatabaseAsync(Ct));
        _client = await _factory.CreateSignedInClientAsync(Ct);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private const string UbuntuOutput = """

        @@hostname
        web01.corp.example
        @@os
        Ubuntu 24.04.1 LTS
        @@kernel
        Linux 6.8.0-45-generic x86_64
        @@connection
        10.0.0.9 51234 10.0.0.30 22
        @@addresses
        1: lo    inet 127.0.0.1/8 scope host lo\       valid_lft forever preferred_lft forever
        2: ens18    inet 10.0.0.30/24 brd 10.0.0.255 scope global ens18\       valid_lft forever preferred_lft forever
        3: docker0    inet 172.17.0.1/16 brd 172.17.255.255 scope global docker0\       valid_lft forever preferred_lft forever
        @@macs
        docker0 02:42:ac:11:00:01
        ens18 bc:24:11:aa:bb:cc
        lo 00:00:00:00:00:00
        @@route
        default via 10.0.0.1 dev ens18 proto dhcp src 10.0.0.30 metric 100
        @@listening
        LISTEN 0      4096       127.0.0.53%lo:53         0.0.0.0:*
        LISTEN 0      4096         0.0.0.0:22         0.0.0.0:*
        LISTEN 0      511          0.0.0.0:443        0.0.0.0:*
        LISTEN 0      200        127.0.0.1:5432       0.0.0.0:*
        LISTEN 0      4096            [::]:22            [::]:*
        LISTEN 0      4096               *:9090             *:*
        @@uidmin
        1000
        @@users
        root:x:0:0:root:/root:/bin/bash
        daemon:x:1:1:daemon:/usr/sbin:/usr/sbin/nologin
        sshd:x:110:65534::/run/sshd:/usr/sbin/nologin
        dana:x:1000:1000:Dana Admin,,,:/home/dana:/bin/bash
        backup-bot:x:1001:1001::/home/backup-bot:/usr/sbin/nologin
        nobody:x:65534:65534:nobody:/nonexistent:/bin/sh
        @@libvirt
        @@neighbors
        10.0.0.1 dev ens18 lladdr aa:bb:cc:00:00:01 REACHABLE
        10.0.0.42 dev ens18 lladdr de:ad:be:ef:00:42 STALE
        10.0.0.9 dev ens18 lladdr 11:22:33:44:55:66 REACHABLE
        10.0.0.30 dev ens18 lladdr bc:24:11:aa:bb:cc REACHABLE
        10.0.0.77 dev ens18  FAILED
        224.0.0.251 dev ens18 lladdr 01:00:5e:00:00:fb PERMANENT
        fe80::1 dev ens18 lladdr aa:bb:cc:00:00:01 router REACHABLE
        10.0.0.1 dev docker0 lladdr aa:bb:cc:00:00:01 STALE
        @@end
        """;

    [Fact]
    public void InternalOutput_IsParsed()
    {
        var findings = InternalScan.Parse(UbuntuOutput);

        Assert.Equal(("web01.corp.example", "10.0.0.30", "BC:24:11:AA:BB:CC", "Ubuntu 24.04.1 LTS"), (findings.Hostname, findings.IpAddress, findings.MacAddress, findings.OperatingSystem));
        // Loopback-only listeners (DNS stub, PostgreSQL) can't be reached, so they aren't services.
        Assert.Equal([22, 443, 9090], findings.Ports.Select(p => p.Port));
        Assert.Equal([ServiceProtocol.Ssh, ServiceProtocol.Https, ServiceProtocol.Https], findings.Ports.Select(p => p.Protocol));
        Assert.Equal(["root", "dana"], findings.Users.Select(u => u.Username));
        Assert.Equal("Dana Admin", findings.Users[1].FullName);
        Assert.False(findings.IsKvmHost);
        // Neighbours: the host's own addresses (10.0.0.30), NKeeper's (10.0.0.9), the incomplete
        // entry, the multicast and link-local ones, and the duplicate 10.0.0.1 are all left out.
        Assert.Equal([("10.0.0.1", "AA:BB:CC:00:00:01"), ("10.0.0.42", "DE:AD:BE:EF:00:42")], findings.Neighbors.Select(n => (n.IpAddress, n.MacAddress)));
    }

    [Fact]
    public void SqlServerInstances_AreOfferedWithTheirInstanceAndPort_AndProblemsExplained()
    {
        var notes = new List<string>();
        var ports = SqlServerInstances.Apply(
            [ScanPorts.Describe(22), ScanPorts.Describe(1433), ScanPorts.Describe(49712)],
            [
                new FoundSqlInstance("MSSQLSERVER", 1433, null, true),
                new FoundSqlInstance("SQLEXPRESS", null, 49712, true),
                new FoundSqlInstance("REPORTING", 14330, 49800, true),
                new FoundSqlInstance("OLD", 1500, null, false),
                new FoundSqlInstance("NEVERSTARTED", null, null, true),
            ],
            notes);

        Assert.Equal([22, 1433, 14330, 49712], ports.Select(p => p.Port));
        var sql = ports.Where(p => p.Protocol == ServiceProtocol.Ssms).ToList();
        Assert.Equal([(1433, (string?)null, "SQL Server (default instance)"), (14330, "REPORTING", "SQL Server (REPORTING)"), (49712, "SQLEXPRESS", "SQL Server (SQLEXPRESS)")],
            sql.Select(p => (p.Port, p.Instance, p.Name!)));
        Assert.Contains(notes, n => n.Contains("SQLEXPRESS", StringComparison.Ordinal) && n.Contains("dynamic port (49712 now)", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.Contains("SQL Server (OLD) has TCP/IP turned off", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.Contains("NEVERSTARTED", StringComparison.Ordinal) && n.Contains("no TCP port yet", StringComparison.Ordinal));
        // A static port wins over the dynamic one it last used.
        Assert.DoesNotContain(notes, n => n.Contains("REPORTING", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("1433", 1433)]
    [InlineData(" 49712 ", 49712)]
    [InlineData("1433,1434", 1433)]
    [InlineData("", null)]
    [InlineData("0", null)]
    [InlineData(null, null)]
    public void SqlServerRegistryPorts_AreRead(string? value, int? port) => Assert.Equal(port, SqlServerInstances.Port(value));

    [Fact]
    public void SqlServerOnLinux_IsFoundFromItsProcessAndConfiguration()
    {
        var output = UbuntuOutput.Replace("@@libvirt\n", "@@libvirt\n@@sqlserver\ninstalled\ntcpport 14333\nlisten 0.0.0.0:14333\nlisten 127.0.0.1:1431\n", StringComparison.Ordinal)
            .Replace("@@uidmin", "LISTEN 0      4096         0.0.0.0:14333      0.0.0.0:*\n@@uidmin", StringComparison.Ordinal);

        var findings = InternalScan.Parse(output);

        var sql = Assert.Single(findings.Ports, p => p.Protocol == ServiceProtocol.Ssms);
        Assert.Equal((14333, (string?)null, "SQL Server (default instance)"), (sql.Port, sql.Instance, sql.Name));

        // Installed but not running: said so, and still offered on its port.
        var stopped = InternalScan.Parse(UbuntuOutput.Replace("@@libvirt\n", "@@libvirt\n@@sqlserver\ninstalled\n", StringComparison.Ordinal));
        Assert.Equal(1433, Assert.Single(stopped.Ports, p => p.Protocol == ServiceProtocol.Ssms).Port);
        Assert.Contains(stopped.Notes, n => n.Contains("isn't listening on port 1433", StringComparison.Ordinal));

        // No SQL Server: nothing about it.
        Assert.DoesNotContain(InternalScan.Parse(UbuntuOutput).Ports, p => p.Protocol == ServiceProtocol.Ssms);
    }

    [Theory]
    // ip neigh show
    [InlineData("10.0.0.5 dev eth0 lladdr aa:bb:cc:dd:ee:ff REACHABLE", "10.0.0.5", "AA:BB:CC:DD:EE:FF")]
    [InlineData("10.0.0.6 dev eth0 FAILED", null, null)]
    [InlineData("fe80::1 dev eth0 lladdr aa:bb:cc:dd:ee:ff router REACHABLE", null, null)]
    // arp -an
    [InlineData("? (192.168.1.1) at a0:b1:c2:d3:e4:f5 [ether] on eth0", "192.168.1.1", "A0:B1:C2:D3:E4:F5")]
    [InlineData("? (192.168.1.9) at <incomplete> on eth0", null, null)]
    public void NeighborLines_FromEitherTool_AreParsed(string line, string? ip, string? mac)
    {
        var parsed = InternalScan.ParseNeighborLine(line);
        Assert.Equal((ip, mac), (parsed.Ip, parsed.Mac));
    }

    [Fact]
    public void Neighbors_AreMatchedByMac_ThenIp_ElseProposed()
    {
        GuestMatcher.Candidate Host(string name, string? ip, string? mac) =>
            new(Guid.NewGuid(), name, null, mac, false, null, null, true, IpAddress: ip);
        var router = Host("router", "10.0.0.1", "AA:BB:CC:00:00:01");
        var db = Host("db", "10.0.0.50", null);
        ScannedNeighbor Seen(string ip, string mac) => new(ip, mac);

        var matched = NeighborMatcher.Match(Guid.NewGuid(), "web01", [Seen("10.0.0.1", "11:11:11:11:11:11"), Seen("10.0.0.50", "DE:AD:BE:EF:00:50"), Seen("10.0.0.99", "DE:AD:BE:EF:00:99")], [router, db], HostLocations.None);

        // MAC wins over IP: the router matches on its IP only when the MAC doesn't, so here it's by IP.
        Assert.Equal(router.Id, matched[0].HostId);
        Assert.Equal("ip", matched[0].MatchedBy);
        Assert.Equal(db.Id, matched[1].HostId);
        Assert.Equal("ip", matched[1].MatchedBy);
        Assert.Null(matched[2].HostId);
        Assert.NotNull(matched[2].NewHost);
        Assert.Equal(("10.0.0.99", "10.0.0.99", "DE:AD:BE:EF:00:99"), (matched[2].NewHost!.Name, matched[2].NewHost!.IpAddress, matched[2].NewHost!.MacAddress));
    }

    [Fact]
    public void Neighbors_MatchByMac_BeforeIp()
    {
        var host = new GuestMatcher.Candidate(Guid.NewGuid(), "moved", null, "AA:BB:CC:00:00:01", false, null, null, true, IpAddress: "10.0.0.2");

        // The neighbour's MAC is this host's, but at a different IP: MAC still wins.
        var matched = NeighborMatcher.Match(Guid.NewGuid(), "web01", [new ScannedNeighbor("10.0.0.9", "AA:BB:CC:00:00:01")], [host], HostLocations.None);

        Assert.Equal(host.Id, matched[0].HostId);
        Assert.Equal("mac", matched[0].MatchedBy);
    }

    [Fact]
    public void InternalOutput_FromNetstat_AndAKvmHost()
    {
        var output = UbuntuOutput
            .Replace("@@libvirt\n", "@@libvirt\nyes\n", StringComparison.Ordinal)
            .Replace(
                "LISTEN 0      4096         0.0.0.0:22         0.0.0.0:*",
                "Active Internet connections (only servers)\nProto Recv-Q Send-Q Local Address           Foreign Address         State\ntcp        0      0 0.0.0.0:5900            0.0.0.0:*               LISTEN\ntcp        0      0 0.0.0.0:3389            0.0.0.0:*               LISTEN",
                StringComparison.Ordinal);

        var findings = InternalScan.Parse(output);

        Assert.True(findings.IsKvmHost);
        Assert.Contains(findings.Ports, p => p.Port == 3389 && p.Protocol == ServiceProtocol.Rdp);
        // On a KVM host, 5900+ are VM consoles, not the host's own VNC.
        Assert.DoesNotContain(findings.Ports, p => p.Port == 5900);
    }

    [Fact]
    public void PortsNKeeperCantConnectWith_AreListed_ButNotOfferedAsServices()
    {
        Assert.All([21, 5985], port => Assert.Null(ScanPorts.Describe(port).Protocol));
        Assert.Equal(ServiceProtocol.Ssms, ScanPorts.Describe(1433).Protocol);
        Assert.Equal("FTP", ScanPorts.Describe(21).Name);
        Assert.Equal(ServiceProtocol.Telnet, ScanPorts.Describe(23).Protocol);
        Assert.Equal(ServiceProtocol.Ssh, ScanPorts.Describe(22).Protocol);
    }

    [Fact]
    public void HostsWithoutAPosixShell_AreExplained()
    {
        var error = Assert.Throws<SessionException>(() => InternalScan.Parse("'sh' is not recognized as an internal or external command"));
        Assert.Contains("Windows PowerShell on Windows", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SSH-2.0-OpenSSH_9.6p1 Ubuntu-3ubuntu13.5", "Ubuntu")]
    [InlineData("SSH-2.0-OpenSSH_9.2p1 Debian-2+deb12u3", "Debian")]
    [InlineData("SSH-2.0-OpenSSH_for_Windows_9.5", "Windows")]
    [InlineData("SSH-2.0-OpenSSH_9.8", null)]
    public void OsIsGuessedFromSshBanners(string banner, string? os) => Assert.Equal(os, ExternalScan.OsFromSshBanner(banner));

    [Fact]
    public void MacAddresses_AreReadFromTheArpTable()
    {
        string[] arp =
        [
            "IP address       HW type     Flags       HW address            Mask     Device",
            "10.0.0.1         0x1         0x2         aa:bb:cc:00:00:01     *        eth0",
            "10.0.0.7         0x1         0x0         00:00:00:00:00:00     *        eth0",
        ];

        Assert.Equal("AA:BB:CC:00:00:01", NeighborTable.FromProcArp(arp, IPAddress.Parse("10.0.0.1")));
        Assert.Null(NeighborTable.FromProcArp(arp, IPAddress.Parse("10.0.0.7")));
    }

    [Fact]
    public async Task InternalScan_ReadsARealServer_OverOneSshLogin()
    {
        ssh.SkipIfUnavailable();
        var host = await CreateHostAsync();

        var first = await ScanAsync(host, "internal", new { serviceIndex = 0, credentialId = host.Credentials[0].Id });
        Assert.Equal("trustRequired", first.Status);

        var scan = await ScanAsync(host, "internal", new { serviceIndex = 0, credentialId = host.Credentials[0].Id, trustFingerprint = first.HostKey!.Fingerprint });

        Assert.Equal("ready", scan.Status);
        var findings = scan.Findings!;
        Assert.Contains("Alpine", findings.OperatingSystem, StringComparison.Ordinal);
        Assert.NotNull(findings.Hostname);
        Assert.NotNull(findings.MacAddress);
        // sshd listens on 2222 in the container; the fake virsh makes it look like a KVM host.
        Assert.Contains(findings.Ports, p => p.Port == 2222);
        Assert.True(findings.IsKvmHost);
        Assert.Contains(findings.Users, u => u.Username == "root");
    }

    [Fact]
    public async Task Connections_UseTheIpAddress_OverTheHostname()
    {
        ssh.SkipIfUnavailable();
        // The hostname can never resolve (.invalid), so connecting at all proves the IP was used.
        var host = await CreateHostAsync(hostname: "never-resolves.invalid");

        var first = await ScanAsync(host, "internal", new { serviceIndex = 0, credentialId = host.Credentials[0].Id });

        Assert.Equal("trustRequired", first.Status);
    }

    [Fact]
    public async Task ExternalScan_FindsTheOpenPort_AndReadsTheSshBanner()
    {
        ssh.SkipIfUnavailable();
        var host = await CreateHostAsync();

        var scan = await ScanAsync(host, "external", new { });

        Assert.Equal("ready", scan.Status);
        Assert.Contains(scan.Findings!.Ports, p => p.Port == ssh.Port);
        Assert.Contains(scan.Findings.Notes, n => n.StartsWith($"SSH on port {ssh.Port} says: SSH-2.0-OpenSSH", StringComparison.Ordinal));
        Assert.Empty(scan.Findings.Users);
    }

    [Fact]
    public async Task Scans_NeedManageAccess()
    {
        var unknown = await _client.SendJsonAsync(HttpMethod.Post, $"/api/hosts/{Guid.NewGuid()}/scan/external", new { }, Ct);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        var host = await CreateHostAsync();
        await _client.SendJsonAsync(HttpMethod.Post, "/api/users", new { userName = "bob", email = "bob@nkeeper.test", role = "User", password = "Bob-Passw0rd-123", mustChangePassword = false }, Ct);
        using var bob = _factory.CreateClient();
        (await bob.LoginAsync("bob", "Bob-Passw0rd-123", Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await bob.SendJsonAsync(HttpMethod.Post, $"/api/hosts/{host.Id}/scan/external", new { }, Ct)).StatusCode);
    }

    private async Task<ScanResponse> ScanAsync(HostResponse host, string kind, object body)
    {
        var response = await _client.SendJsonAsync(HttpMethod.Post, $"/api/hosts/{host.Id}/scan/{kind}", body, Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ScanResponse>(Json, Ct))!;
    }

    private async Task<HostResponse> CreateHostAsync(string? hostname = null)
    {
        var response = await _client.SendJsonAsync(HttpMethod.Post, "/api/hosts", new
        {
            name = $"scan-{Guid.NewGuid():N}",
            hostname,
            ipAddress = SshServerFixture.Address,
            services = new[] { new { protocol = "Ssh", port = (int?)(ssh.UnavailableReason is null ? ssh.Port : 22) } },
            credentials = new[] { new { username = SshServerFixture.UserName, password = SshServerFixture.Password } },
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<HostResponse>(Json, Ct))!;
    }
}
