using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using NKeeper.Api.Contracts.Inventory;
using NKeeper.Api.Inventory;
using NKeeper.Api.Inventory.Scanning;
using NKeeper.Api.Tests.Infrastructure;
using NKeeper.Infrastructure.Inventory;

namespace NKeeper.Api.Tests;

/// <summary>What scans read about network interfaces, and how it's combined with what a host has.</summary>
public sealed class ScannedInterfaceTests
{
    private const string Mac1 = "BC:24:11:00:00:01";
    private const string Mac2 = "BC:24:11:00:00:02";

    private static HostInterface Nic(string? name, string? mac, string? network, int? vlan, params string[] addresses) =>
        new(name, mac, network, vlan, [.. addresses.Select(a => new HostInterfaceAddress(a))]);

    private static void AssertSame(IReadOnlyList<HostInterface> expected, IReadOnlyList<HostInterface> actual) =>
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));

    [Fact]
    public void Linux_SeveralInterfacesAddressesAndVlans_WithoutInternalNetworks()
    {
        var found = ScannedInterfaces.OnLinux(
            [
                @"1: lo    inet 127.0.0.1/8 scope host lo\       valid_lft forever",
                @"2: eth0    inet 10.0.0.5/24 brd 10.0.0.255 scope global eth0\       valid_lft forever",
                @"2: eth0    inet 10.0.0.6/24 brd 10.0.0.255 scope global secondary eth0\       valid_lft forever",
                @"2: eth0    inet6 2001:db8::5/64 scope global dynamic mngtmpaddr \       valid_lft 86000sec",
                @"2: eth0    inet6 2001:db8::abcd/64 scope global temporary dynamic \       valid_lft 86000sec",
                @"2: eth0    inet6 fe80::1/64 scope link \       valid_lft forever",
                @"3: eth0.20    inet 10.20.0.5/24 brd 10.20.0.255 scope global eth0.20\       valid_lft forever",
                @"4: vmbr30    inet 10.30.0.5/24 scope global vmbr30\       valid_lft forever",
                @"5: docker0    inet 172.17.0.1/16 scope global docker0\       valid_lft forever",
                @"6: br-0123456789ab    inet 172.18.0.1/16 scope global br-0123456789ab\       valid_lft forever",
                @"7: virbr0    inet 192.168.122.1/24 scope global virbr0\       valid_lft forever",
            ],
            [$"eth0 {Mac1}", $"eth0.20 {Mac1}", $"vmbr30 {Mac2}", "lo 00:00:00:00:00:00"],
            [
                @"3: eth0.20@eth0: <BROADCAST,MULTICAST,UP,LOWER_UP> mtu 1500 qdisc noqueue state UP mode DEFAULT\    link/ether bc:24:11:00:00:01 brd ff:ff:ff:ff:ff:ff promiscuity 0 \    vlan protocol 802.1Q id 20 <REORDER_HDR> addrgenmode eui64",
                @"8: eno1.30@eno1: <BROADCAST,MULTICAST,UP> mtu 1500 qdisc noqueue master vmbr30 state UP\    link/ether bc:24:11:00:00:02 brd ff:ff:ff:ff:ff:ff promiscuity 1 \    vlan protocol 802.1Q id 30 <REORDER_HDR>",
            ],
            [], []);

        AssertSame(
            [
                Nic("eth0", Mac1, null, null, "10.0.0.5/24", "10.0.0.6/24", "2001:db8::5/64"),
                Nic("eth0.20", Mac1, null, 20, "10.20.0.5/24"),
                Nic("vmbr30", Mac2, null, 30, "10.30.0.5/24"),
            ],
            found);
    }

    [Fact]
    public void Proxmox_CardsHaveTheirVlanTagAndStaticAddresses()
    {
        AssertSame(
            [Nic(null, Mac1, null, 20, "10.0.0.5/24"), Nic(null, Mac2, null, null)],
            ScannedInterfaces.OnProxmox(
                "net0: virtio=bc:24:11:00:00:01,bridge=vmbr0,firewall=1,tag=20;net1: e1000=BC:24:11:00:00:02,bridge=vmbr1;ipconfig0: ip=10.0.0.5/24,gw=10.0.0.1;ipconfig1: ip=dhcp;", null));
        AssertSame(
            [Nic("eth0", Mac1, null, 42, "10.0.0.53/24", "2001:db8::53/64")],
            ScannedInterfaces.OnProxmox("net0: name=eth0,bridge=vmbr0,gw=10.0.0.1,hwaddr=BC:24:11:00:00:01,ip=10.0.0.53/24,ip6=2001:db8::53/64,tag=42,type=veth;", null));
        // A MAC address alone isn't worth an interface.
        Assert.Empty(ScannedInterfaces.OnProxmox("net0: virtio=BC:24:11:00:00:01,bridge=vmbr0;", null));
        Assert.Empty(ScannedInterfaces.OnProxmox(null, null));
    }

    [Fact]
    public void Libvirt_CardsHaveTheirAddressesAndVlans() =>
        AssertSame(
            [Nic(null, Mac1, null, null, "192.168.122.20/24", "10.0.0.7"), Nic(null, Mac2, null, 42)],
            ScannedInterfaces.OnLibvirt([Mac1, Mac2], "bc:24:11:00:00:01=192.168.122.20/24,bc:24:11:00:00:01=192.168.122.20/0,bc:24:11:00:00:01=10.0.0.7/0,", "bc:24:11:00:00:02=42,", null, new BridgeVlans([], [])));

    [Fact]
    public void Windows_MasksArePrefixes_AndASingleAddressBehindNatIsNoted()
    {
        var found = ScannedInterfaces.OnWindows(
            [new WindowsAdapter(4, ["192.168.1.9", "fe80::9"], ["255.255.255.0", "64"], "00:15:5D:00:00:09", "Intel(R) Ethernet", [])], [], [], "10.5.1.9");
        AssertSame([new HostInterface("Intel(R) Ethernet", "00:15:5D:00:00:09", null, null, [new("192.168.1.9/24", "10.5.1.9")])], found);
        Assert.Null(ScannedInterfaces.Prefix("255.0.255.0"));
        Assert.Equal(32, ScannedInterfaces.Prefix("255.255.255.255"));
    }

    [Fact]
    public void WindowsResults_NameTheAdapters_WithTheirVlans()
    {
        // The document wmi_scan.py (RPC) and windows_collect.ps1 (RDP and SSH) both make.
        using var document = JsonDocument.Parse("""
            {"system":[],"os":[],"users":[],"ports":[],"notes":[],
             "adapters":[
               {"InterfaceIndex":4,"IPAddress":["10.0.0.9","10.0.0.10","fe80::9","2001:db8::9","2001:db8::aaaa"],"IPSubnet":["255.255.255.0","255.255.255.0","64","64","128"],"MACAddress":"00:15:5D:00:00:09","Description":"Intel(R) Ethernet"},
               {"InterfaceIndex":7,"IPAddress":["10.20.0.9"],"IPSubnet":["255.255.0.0"],"MACAddress":"00:15:5D:00:00:0A","Description":"Microsoft Network Adapter Multiplexor Driver"},
               {"InterfaceIndex":9,"IPAddress":["172.20.0.1"],"IPSubnet":["255.255.240.0"],"MACAddress":"00:15:5D:00:00:0B","Description":"Hyper-V Virtual Ethernet Adapter"}],
             "netAdapters":[{"InterfaceIndex":4,"Name":"Ethernet","VlanID":0},{"InterfaceIndex":7,"Name":"Team1 - VLAN 20","VlanID":20},{"InterfaceIndex":9,"Name":"vEthernet (Default Switch)","VlanID":null}]}
            """);
        AssertSame(
            [
                Nic("Ethernet", "00:15:5D:00:00:09", null, null, "10.0.0.9/24", "10.0.0.10/24", "2001:db8::9/64"),
                Nic("Team1 - VLAN 20", "00:15:5D:00:00:0A", null, 20, "10.20.0.9/16"),
            ],
            HostInterfaces.FromResponse(ImpacketWmiScan.Parse("10.0.0.9", document.RootElement).Interfaces));
    }

    [Fact]
    public void Nat_IsNotedOnTheAddressReached_OnlyWhenTheHostLacksTheOutsideOne()
    {
        IReadOnlyList<HostInterface> own = [Nic("eth0", Mac1, null, null, "192.168.1.5/24", "192.168.1.6/24")];
        var behind = ScannedInterfaces.WithNat(own, "10.5.1.5", "192.168.1.5");
        Assert.Equal([("192.168.1.5/24", "10.5.1.5"), ("192.168.1.6/24", null)], behind[0].Addresses.Select(a => (a.Address, a.NatAddress)));

        AssertSame(own, ScannedInterfaces.WithNat(own, "192.168.1.6", "192.168.1.5"));
        AssertSame(own, ScannedInterfaces.WithNat(own, "web01.example.com", "192.168.1.5"));
        AssertSame(own, ScannedInterfaces.WithNat(own, "127.0.0.1", "192.168.1.5"));
    }

    [Fact]
    public void AHypervisorsView_SetsTheVlan_AndKeepsWhatTheVmHas()
    {
        var combined = HostInterfaces.WithHypervisors(
            [Nic("ens18", Mac1, "Office LAN", 10, "10.0.0.5/24"), Nic("ens18.7", Mac1, null, 7, "10.7.0.5/24"), Nic("ens19", Mac2, null, 30)],
            [Nic(null, Mac1, null, 20, "10.0.0.99/24"), Nic(null, Mac2, null, null, "10.30.0.5/24"), Nic(null, "BC:24:11:00:00:03", null, 40)]);

        AssertSame(
            [
                Nic("ens18", Mac1, "Office LAN", 20, "10.0.0.5/24"),
                Nic("ens18.7", Mac1, null, 7, "10.7.0.5/24"),
                Nic("ens19", Mac2, null, 30, "10.30.0.5/24"),
                Nic(null, "BC:24:11:00:00:03", null, 40),
            ],
            combined);
        // Nothing new the second time.
        Assert.True(HostInterfaces.Same(combined, HostInterfaces.WithHypervisors(combined, [Nic(null, Mac1, null, 20, "10.0.0.99/24")])));
    }

    [Fact]
    public void MergingHosts_FillsInTheKeptOnesInterfaces()
    {
        var merged = HostInterfaces.Merge(
            [Nic("eth0", null, null, null, "10.0.0.5")],
            [
                new HostInterface("eth0", Mac1, "Office LAN", 20, [new("10.0.0.5/24", "10.5.1.5"), new("10.0.0.6/24")]),
                Nic("eth0.30", Mac1, null, 30, "10.30.0.5/24"),
            ]);
        AssertSame(
            [new HostInterface("eth0", Mac1, "Office LAN", 20, [new("10.0.0.5", "10.5.1.5"), new("10.0.0.6/24")]), Nic("eth0.30", Mac1, null, 30, "10.30.0.5/24")],
            merged);
    }

    [Fact]
    public void ScanOutput_GivesTheHostsInterfaces_AndEachVms_WhichAreProposed()
    {
        const string output = """
            @@connection
            10.0.0.9 51234 10.0.0.10 22
            @@addresses
            2: vmbr0    inet 10.0.0.10/24 scope global vmbr0
            @@macs
            vmbr0 BC:24:11:00:00:0A
            @@vlans
            @@libvirtvms
            9f0c6b5e-1111-4a2b-9c3d-000000000001	web01	running	52:54:00:aa:bb:01,	192.168.122.20,	4	8388608	52:54:00:aa:bb:01=192.168.122.20/24,	52:54:00:aa:bb:01=42,
            @@proxmox
            node	pve1
            vm	qemu	pve1	101	app01	BC:24:11:00:00:01,		4	2	16384	net0: virtio=BC:24:11:00:00:01,bridge=vmbr0,tag=20;
            @@end
            """;

        var findings = InternalScan.Parse(output);

        AssertSame([Nic("vmbr0", "BC:24:11:00:00:0A", null, null, "10.0.0.10/24")], HostInterfaces.FromResponse(findings.Interfaces));
        AssertSame([Nic(null, "52:54:00:AA:BB:01", null, 42, "192.168.122.20/24")], HostInterfaces.FromResponse(findings.Guests[0].Interfaces));
        AssertSame([Nic(null, Mac1, null, 20)], HostInterfaces.FromResponse(findings.Guests[1].Interfaces));

        var node = new GuestMatcher.Candidate(Guid.NewGuid(), "pve1", null, null, false, null, null, true);
        var guest = findings.Guests[1];
        GuestMatcher.Candidate Vm(int? vlan) => new(
            Guid.NewGuid(), "app01", null, null, true, node.Id, guest.VirtualMachineId, true, 8, 16384, Interfaces: [Nic("ens18", Mac1, "Office LAN", vlan, "10.0.0.5/24")]);
        var known = GuestMatcher.Match(node.Id, [guest], [node, Vm(20)]).Single();
        Assert.Equal((false, "Already linked."), (known.LinkProposed, known.Note));
        var moved = GuestMatcher.Match(node.Id, [guest], [node, Vm(10)]).Single();
        Assert.Equal((true, "Updates its network interfaces."), (moved.LinkProposed, moved.Note));
    }

    [Theory]
    [InlineData("10.0.0.5", "10.0.0.5")]
    [InlineData(" 10.0.0.5/24 ", "10.0.0.5/24")]
    [InlineData("2001:DB8::5/64", "2001:db8::5/64")]
    [InlineData("10.0.0.5/33", null)]
    [InlineData("10.0.0/24", null)]
    [InlineData("10.0.0.5/", null)]
    [InlineData("10.0.0.5/24/1", null)]
    public void InterfaceAddresses_AreNormalized(string value, string? expected) =>
        Assert.Equal(expected, NetworkAddress.TryNormalizeInterfaceAddress(value, out var normalized) ? normalized : null);
}

public sealed class HostInterfaceEndpointTests(PostgresServerFixture postgres) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NKeeperApiFactory _factory = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = new NKeeperApiFactory(await postgres.CreateDatabaseAsync(Ct));
        _client = await _factory.CreateSignedInClientAsync(Ct);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static readonly object[] TwoInterfaces =
    [
        new
        {
            name = " eth0 ", macAddress = "bc-24-11-00-00-01", networkName = "Office LAN", vlanId = (int?)20,
            addresses = new object[] { new { address = "10.0.0.5/24", natAddress = "10.5.1.5" }, new { address = "10.0.0.6" }, new { address = "" } },
        },
        new { name = "", addresses = Array.Empty<object>() },
        new { name = "eth1", networkName = "Storage" },
    ];

    private async Task<HostResponse> CreateAsync(object body)
    {
        var response = await _client.SendJsonAsync(HttpMethod.Post, "/api/hosts", body, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<HostResponse>(Json, Ct))!;
    }

    [Fact]
    public async Task Interfaces_AreSaved_KeptWhenLeftOut_AndRemovedWhenEmpty()
    {
        var host = await CreateAsync(new { name = "web01", ipAddress = "10.0.0.5", interfaces = TwoInterfaces });

        Assert.Equal(["eth0", "eth1"], host.Interfaces.Select(i => i.Name));
        var eth0 = host.Interfaces[0];
        Assert.Equal(("BC:24:11:00:00:01", "Office LAN", 20), (eth0.MacAddress, eth0.NetworkName, eth0.VlanId));
        Assert.Equal([("10.0.0.5/24", "10.5.1.5"), ("10.0.0.6", null)], eth0.Addresses.Select(a => (a.Address, a.NatAddress)));

        async Task<HostResponse> UpdateAsync(object body)
        {
            var response = await _client.SendJsonAsync(HttpMethod.Put, $"/api/hosts/{host.Id}", body, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<HostResponse>(Json, Ct))!;
        }

        // A client that doesn't know about interfaces doesn't erase them.
        var kept = await UpdateAsync(new { name = "web01b", ipAddress = "10.0.0.5", version = host.Version });
        Assert.Equal(2, kept.Interfaces.Count);
        var cleared = await UpdateAsync(new { name = "web01b", ipAddress = "10.0.0.5", interfaces = Array.Empty<object>(), version = kept.Version });
        Assert.Empty(cleared.Interfaces);
    }

    [Fact]
    public async Task InvalidInterfaces_AreReportedByField()
    {
        var response = await _client.SendJsonAsync(HttpMethod.Post, "/api/hosts", new
        {
            name = "web01",
            ipAddress = "10.0.0.5",
            interfaces = new object[]
            {
                new { name = "eth0", addresses = new object[] { new { address = "10.0.0.5" }, new { address = "10.0.0.500" }, new { natAddress = "10.5.1.5" } } },
                new { name = "eth1", vlanId = 5000 },
                new { name = "eth2", macAddress = "nope" },
            },
        }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").EnumerateObject().Select(e => e.Name).ToList();
        foreach (var key in new[] { "interfaces[2].macAddress", "interfaces[0].addresses[1].address", "interfaces[0].addresses[2].address", "interfaces[1].vlanId" })
        {
            Assert.Contains(key, errors, StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task LinkingAVm_AddsWhatItsHypervisorKnows()
    {
        var node = await CreateAsync(new { name = "pve1", ipAddress = "10.0.0.10" });
        var vm = await CreateAsync(new { name = "app01", ipAddress = "10.0.0.5", interfaces = new object[] { new { name = "ens18", macAddress = "BC:24:11:00:00:01", networkName = "Office LAN" } } });
        var response = await _client.SendJsonAsync(HttpMethod.Post, "/api/hosts/hypervisor-links", new
        {
            links = new[] { new { guestId = vm.Id, hypervisorId = node.Id, interfaces = new object[] { new { macAddress = "BC:24:11:00:00:01", vlanId = 20, addresses = Array.Empty<object>() } } } },
        }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var linked = Assert.Single((await response.Content.ReadFromJsonAsync<List<HostResponse>>(Json, Ct))!);
        var nic = Assert.Single(linked.Interfaces);
        Assert.Equal(("ens18", "Office LAN", 20), (nic.Name, nic.NetworkName, nic.VlanId));
    }
}
