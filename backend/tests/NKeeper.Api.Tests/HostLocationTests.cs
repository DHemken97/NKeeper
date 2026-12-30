using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using NKeeper.Api.Contracts.Inventory;
using NKeeper.Api.Inventory;
using NKeeper.Api.Inventory.Scanning;
using NKeeper.Api.Tests.Infrastructure;
using NKeeper.Infrastructure.Inventory;

namespace NKeeper.Api.Tests;

/// <summary>Telling sites with the same IP addresses apart, by location tags and by their gateways.</summary>
public sealed class HostLocationTests
{
    private const string Router1 = "AA:BB:CC:00:00:01";
    private const string Router2 = "AA:BB:CC:00:00:02";
    private static readonly HostLocations Tagged = new(usesTags: true);

    private static GuestMatcher.Candidate Host(string name, string? ip, string? site = null, string? gateway = null, string? mac = null, bool vm = false, Guid? hypervisor = null) =>
        new(Guid.NewGuid(), name, null, mac, vm, hypervisor, null, true, IpAddress: ip,
            Interfaces: gateway is null ? [] : [new HostInterface("eth0", null, null, null, [new(ip + "/24")], gateway)],
            LocationTags: site is null ? [] : [("site", site)]);

    [Theory]
    [InlineData("site=a", "site=A", "Same")]
    [InlineData("site=a", "site=b", "Different")]
    [InlineData("site=a", "", "Unknown")]
    [InlineData("dc=1;site=a", "dc=1", "Unknown")]
    [InlineData("dc=1;site=a", "dc=2", "Different")]
    [InlineData("dc=1;site=a", "dc=1;site=b", "Different")]
    [InlineData("dc=1;site=a", "SITE=a;dc=1", "Same")]
    [InlineData("", "", "Unknown")]
    public void TagsDecide_WhetherHostsAreAtTheSamePlace(string a, string b, string expected)
    {
        static List<(string, string)> Tags(string text) => [.. text.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(t => (t.Split('=')[0], t.Split('=')[1]))];
        Assert.Equal(expected, HostLocations.CompareTags(Tags(a), Tags(b)).ToString());
    }

    [Fact]
    public void WithoutTags_TheGatewaysMacDecides_UnlessRedundantGatewaysShareIt()
    {
        var a = Host("a", "192.168.1.5", gateway: Router1);
        Assert.Equal(Place.Same, HostLocations.Compare(a, Host("b", "192.168.1.6", gateway: Router1), "192.168.1.6"));
        Assert.Equal(Place.Different, HostLocations.Compare(a, Host("b", "192.168.1.6", gateway: Router2), "192.168.1.6"));
        // Different networks say nothing about each other; neither does a virtual router's MAC address.
        Assert.Equal(Place.Unknown, HostLocations.Compare(a, Host("b", "192.168.2.6", gateway: Router2), "192.168.2.6"));
        Assert.Equal(Place.Unknown, HostLocations.Compare(Host("a", "10.0.0.5", gateway: "00:00:5E:00:01:0A"), Host("b", "10.0.0.6", gateway: "00:00:5E:00:01:0A"), "10.0.0.6"));
        // Tags outrank it: copies of a virtual router can share a MAC address too.
        Assert.Equal(Place.Different, HostLocations.Compare(Host("a", "10.0.0.5", "x", Router1), Host("b", "10.0.0.6", "y", Router1), "10.0.0.6"));
    }

    [Theory]
    [InlineData("10.1.2.3/16", "10.1.200.1", true)]
    [InlineData("10.1.2.3/16", "10.2.0.1", false)]
    [InlineData("10.1.2.3/23", "10.1.3.9", true)]
    [InlineData("10.1.2.3", "10.1.2.9", true)]
    [InlineData("10.1.2.3", "10.1.3.9", false)]
    [InlineData("2001:db8::5/64", "2001:db8::9", true)]
    [InlineData("10.1.2.3/24", "2001:db8::9", false)]
    [InlineData("10.1.2.3/0", "8.8.8.8", true)]
    public void AnInterfacesNetwork_ContainsAddresses(string own, string address, bool expected) => Assert.Equal(expected, HostLocations.Contains(own, address));

    [Fact]
    public void TagsAreInherited_FromTheNearestHostWithOne()
    {
        var (top, node, vm) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        static HostTag Tag(string name, string value, bool inheritable = true) => new() { Name = name, Value = value, Inheritable = inheritable };
        var hosts = new Dictionary<Guid, (Guid?, IReadOnlyList<HostTag>)>
        {
            [top] = (vm, [Tag("site", "far"), Tag("dc", "1"), Tag("env", "prod")]),
            [node] = (top, [Tag("Site", "near")]),
            [vm] = (node, []),
        };
        IReadOnlyList<(string, string)> Of(Guid id) => HostLocations.Effective(id, ["site", "dc"], h => hosts.TryGetValue(h, out var found) ? found : null);

        Assert.Equal([("Site", "near"), ("dc", "1")], Of(vm));
        hosts[node] = (top, [Tag("site", "private", inheritable: false)]);
        Assert.Equal([("dc", "1")], Of(vm));
        Assert.Equal([("site", "private"), ("dc", "1")], Of(node));
    }

    [Fact]
    public void Neighbors_AreHostsAtTheSameLocation()
    {
        var scanned = Host("a-web", "192.168.1.5", "a");
        var (here, there) = (Host("a-db", "192.168.1.9", "a"), Host("b-db", "192.168.1.9", "b"));
        var (elsewhere, untagged) = (Host("b-app", "192.168.1.7", "b"), Host("old", "192.168.1.8"));
        var copy = Host("b-mail", "192.168.1.20", "b", mac: "52:54:00:00:00:01", vm: true);

        var found = NeighborMatcher.Match(scanned.Id, "a-web",
            [new("192.168.1.9", null), new("192.168.1.7", null), new("192.168.1.8", null), new("192.168.1.20", "52:54:00:00:00:01")],
            [there, here, scanned, elsewhere, untagged, copy], Tagged);

        Assert.Equal(here.Id, found[0].HostId);
        // Site b's host with that address is another machine.
        Assert.Null(found[1].HostId);
        Assert.NotNull(found[1].NewHost);
        // It isn't known where this one is: neither matched nor proposed as new.
        Assert.Null(found[2].HostId);
        Assert.Null(found[2].NewHost);
        Assert.Contains("location tags", found[2].Note, StringComparison.Ordinal);
        // A copied VM has the same MAC address.
        Assert.Null(found[3].HostId);
        Assert.NotNull(found[3].NewHost);

        // Neither host has a location: as without the setting.
        var other = Host("plain", "192.168.1.30");
        Assert.Equal(untagged.Id, NeighborMatcher.Match(other.Id, "plain", [new("192.168.1.8", null)], [other, untagged], Tagged).Single().HostId);
    }

    [Fact]
    public void Neighbors_WithoutLocationTags_GoByTheGateway_AndArentGuessed()
    {
        var scanned = Host("web", "192.168.1.5", gateway: Router1);
        var (here, there) = (Host("db1", "192.168.1.9", gateway: Router1), Host("db2", "192.168.1.9", gateway: Router2));
        Assert.Equal(here.Id, NeighborMatcher.Match(scanned.Id, "web", [new("192.168.1.9", null)], [there, here, scanned], HostLocations.None).Single().HostId);

        var (one, two) = (Host("x1", "192.168.1.40"), Host("x2", "192.168.1.40"));
        var unclear = NeighborMatcher.Match(scanned.Id, "web", [new("192.168.1.40", null)], [scanned, one, two], HostLocations.None).Single();
        Assert.Null(unclear.HostId);
        Assert.Null(unclear.NewHost);
        Assert.Contains("“x1”, “x2”", unclear.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void Guests_AreNotTheCopiesAtAnotherLocation()
    {
        var node = Host("kvm-a", "10.0.0.1", "a");
        var copy = Host("web01", "192.168.1.5", "b", mac: "52:54:00:00:00:01", vm: true);
        var guest = new ScannedGuest("libvirt", "libvirt:1", "web01", "running", null, true, ["52:54:00:00:00:01"], ["192.168.1.5"]);

        var found = GuestMatcher.Match(node.Id, [guest], [node, copy]).Single();
        Assert.Null(found.GuestHostId);
        Assert.NotNull(found.NewHost);

        // Untagged, it can be this one; and its VM identity always says so.
        Assert.Equal(copy.Id, GuestMatcher.Match(node.Id, [guest], [node, copy with { LocationTags = [] }]).Single().GuestHostId);
        Assert.Equal(copy.Id, GuestMatcher.Match(node.Id, [guest], [node, copy with { VirtualMachineId = "libvirt:1" }]).Single().GuestHostId);
    }

    [Fact]
    public void NetworkDevices_MatchTheirNatAddressAndInterfaces()
    {
        var web = Host("web", "192.168.1.5") with { Interfaces = [new HostInterface("eth1", "BC:24:11:00:00:07", null, null, [new("192.168.1.5/24", "10.5.1.5")])] };
        var main = Host("gw", "10.5.1.6") with { Interfaces = [] };
        var claims = Host("claims", "10.9.9.9") with { Interfaces = [new HostInterface("eth0", null, null, null, [new("192.168.7.7", "10.5.1.6")])] };
        var matcher = new NetworkDeviceMatcher([claims, web, main]);

        Assert.Equal((web, "ip"), matcher.Match(null, "10.5.1.5", []));
        Assert.Equal((web, "mac"), matcher.Match("BC:24:11:00:00:07", "10.0.0.1", []));
        // A host's main address goes before another's NAT one.
        Assert.Equal((main, "ip"), matcher.Match(null, "10.5.1.6", []));
    }

    [Fact]
    public void Linux_TheGatewaysMac_ComesFromTheNeighbourTable()
    {
        var found = ScannedInterfaces.OnLinux(
            ["2: eth0    inet 192.168.1.5/24 scope global eth0", "3: eth1    inet 10.0.0.5/24 scope global eth1"], [], [],
            ["default via 192.168.1.1 dev eth0 proto dhcp src 192.168.1.5 metric 100", "default via 10.0.0.1 dev eth1 metric 200"],
            ["192.168.1.1 dev eth9 lladdr 11:11:11:11:11:11 STALE", "192.168.1.1 dev eth0 lladdr aa:bb:cc:00:00:01 REACHABLE", "192.168.1.10 dev eth0 lladdr 22:22:22:22:22:22 STALE", "10.0.0.1 dev eth1 FAILED"]);

        Assert.Equal([Router1, null], found.Select(i => i.GatewayMac));
    }

    [Fact]
    public void Windows_TheGatewaysMac_ComesFromTheNeighbourTable()
    {
        using var document = JsonDocument.Parse("""
            {"system":[],"os":[],"users":[],"ports":[],"notes":[],
             "adapters":[{"InterfaceIndex":4,"IPAddress":["192.168.1.9"],"IPSubnet":["255.255.255.0"],"DefaultIPGateway":["192.168.1.1"],"MACAddress":"00:15:5D:00:00:09","Description":"Ethernet"},
                         {"InterfaceIndex":5,"IPAddress":["10.0.0.9"],"IPSubnet":["255.255.255.0"],"DefaultIPGateway":null,"MACAddress":"00:15:5D:00:00:0A","Description":"Storage"}],
             "netAdapters":[],
             "netNeighbors":[{"InterfaceIndex":5,"IPAddress":"192.168.1.1","LinkLayerAddress":"11-11-11-11-11-11"},{"InterfaceIndex":4,"IPAddress":"192.168.1.1","LinkLayerAddress":"AA-BB-CC-00-00-01"}]}
            """);
        Assert.Equal([Router1, null], ImpacketWmiScan.Parse("192.168.1.9", document.RootElement).Interfaces.Select(i => i.GatewayMac));
    }

    [Fact]
    public void BridgeVlans_ApplyToTheVmsOnThem_UnlessTheVmHasItsOwn()
    {
        const string mac1 = "52:54:00:00:00:01", mac2 = "52:54:00:00:00:02", mac3 = "52:54:00:00:00:03", mac4 = "52:54:00:00:00:04", mac5 = "52:54:00:00:00:05";
        var bridges = new BridgeVlans(
            [@"8: eno1.20@eno1: <UP> mtu 1500 master br20 state UP\    vlan protocol 802.1Q id 20 <REORDER_HDR>"],
            ["vnet2 30", "vnet3 1", "eno1 1"]);

        var found = ScannedInterfaces.OnLibvirt(
            [mac1, mac2, mac3, mac4, mac5], null, $"{mac4}=42,",
            $"{mac1}=vnet1|br20,{mac2}=vnet2|br0,{mac3}=vnet3|br0,{mac4}=vnet4|br20,{mac5}=-|eno1.20,", bridges);
        // The third's port has the VLAN every port starts with, 1: that says nothing.
        Assert.Equal([(mac1, 20), (mac2, 30), (mac3, null), (mac4, 42), (mac5, 20)], found.Select(i => (i.MacAddress!, i.VlanId)));

        const string cards = "net0: virtio=BC:24:11:00:00:01,bridge=br20;net1: virtio=BC:24:11:00:00:02,bridge=br20,tag=7;";
        Assert.Equal([20, 7], ScannedInterfaces.OnProxmox(cards, bridges).Select(i => i.VlanId));
        // Another node's bridges aren't known.
        Assert.Equal([null, 7], ScannedInterfaces.OnProxmox(cards, null).Select(i => i.VlanId));
    }
}

/// <summary>Settings ▸ Limits ▸ Tags that say where a host is; and that a gateway's MAC address is kept.</summary>
public sealed class LocationTagSettingTests(PostgresServerFixture postgres) : IAsyncLifetime
{
    private NKeeperApiFactory _factory = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _factory = new NKeeperApiFactory(await postgres.CreateDatabaseAsync(Ct));

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task TagsMustExist_AndAreSavedTidied()
    {
        using var admin = await _factory.CreateSignedInClientAsync(Ct);
        var created = await admin.SendJsonAsync(HttpMethod.Post, "/api/hosts", new
        {
            name = "web",
            ipAddress = "192.168.1.5",
            tags = new[] { new { name = "Site", value = "east" }, new { name = "datacenter", value = "dc1" } },
            interfaces = new[] { new { name = "eth0", gatewayMac = "aa-bb-cc-00-00-01", addresses = new[] { new { address = "192.168.1.5/24" } } }, new { name = "eth1", gatewayMac = "nonsense", addresses = new[] { new { address = "10.0.0.5" } } } },
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var host = await created.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(["AA:BB:CC:00:00:01", null], host.GetProperty("interfaces").EnumerateArray().Select(i => i.GetProperty("gatewayMac").GetString()));

        var unknown = await admin.SendJsonAsync(HttpMethod.Put, "/api/admin/limits", new { locationTags = "site, sight" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Contains("sight", await unknown.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        (await admin.SendJsonAsync(HttpMethod.Put, "/api/admin/limits", new { locationTags = " datacenter,site ;SITE" }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal("datacenter, site", (await admin.GetFromJsonAsync<JsonElement>("/api/settings/limits", Ct)).GetProperty("locationTags").GetString());

        // The last host with the tag going away doesn't get in the way of saving the other limits.
        (await admin.SendJsonAsync(HttpMethod.Delete, $"/api/hosts/{host.GetProperty("id").GetString()}", new { }, Ct)).EnsureSuccessStatusCode();
        (await admin.SendJsonAsync(HttpMethod.Put, "/api/admin/limits", new { locationTags = "datacenter, site" }, Ct)).EnsureSuccessStatusCode();
        (await admin.SendJsonAsync(HttpMethod.Put, "/api/admin/limits", new { locationTags = "" }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(JsonValueKind.Null, (await admin.GetFromJsonAsync<JsonElement>("/api/settings/limits", Ct)).GetProperty("locationTags").ValueKind);
    }
}
