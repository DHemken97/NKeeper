using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using NKeeper.Infrastructure.Inventory;

namespace NKeeper.Api.Inventory.Scanning;

/// <summary>A Win32_NetworkAdapterConfiguration row. Subnets are IPv4 masks and IPv6 prefix lengths, one per address.</summary>
internal sealed record WindowsAdapter(int? Index, string[] Ips, string[] Subnets, string? Mac, string? Description, string[] Gateways);

/// <summary>An MSFT_NetNeighbor row: a machine in Windows' ARP table.</summary>
internal sealed record NetNeighbor(int? Index, string? Ip, string? Mac);

/// <summary>An MSFT_NetAdapter row: what Windows calls the adapter ("Ethernet 2"), and its VLAN (0 for none).</summary>
internal sealed record NetAdapter(int? Index, string? Name, int? VlanId);

/// <summary>The VLANs a hypervisor's bridges put their VMs on, when the VM's own configuration doesn't say.</summary>
/// <param name="links"><c>ip -d -o link show type vlan</c></param>
/// <param name="ports">"vnet3 20" lines: a bridge port, and the VLAN of its untagged traffic.</param>
internal sealed class BridgeVlans(IEnumerable<string> links, IEnumerable<string> ports)
{
    private readonly Dictionary<string, int> _interfaces = ScannedInterfaces.Vlans(links);
    private readonly Dictionary<string, int> _ports = ports.Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        // 1 is what every port has until it's configured, on bridges that don't use VLANs too.
        .Where(p => p.Length == 2 && ScannedInterfaces.Vlan(p[1]) is > 1)
        .DistinctBy(p => p[0]).ToDictionary(p => p[0], p => ScannedInterfaces.Vlan(p[1])!.Value, StringComparer.Ordinal);

    /// <param name="port">The VM's port on the host, e.g. "vnet3"; null when it isn't running.</param>
    /// <param name="bridge">The bridge it's on, or the VLAN interface it's directly connected to.</param>
    public int? Of(string? port, string? bridge) =>
        port is not null && _ports.TryGetValue(port, out var own) ? own
        : bridge is not null && _interfaces.TryGetValue(bridge, out var uplink) ? uplink
        : null;
}

/// <summary>The network interfaces a scan finds: the scanned host's own, and those a hypervisor gives its VMs.</summary>
internal static partial class ScannedInterfaces
{
    /// <summary>
    /// A Linux host's interfaces that have an address. Left out: loopback and link-local addresses, temporary
    /// IPv6 ones, and the internal networks of containers and VMs, whose addresses repeat on every machine.
    /// </summary>
    /// <param name="addresses"><c>ip -o addr show</c></param>
    /// <param name="macs">"eth0 aa:bb:cc:dd:ee:ff" lines.</param>
    /// <param name="vlans"><c>ip -d -o link show type vlan</c></param>
    /// <param name="routes"><c>ip route show default</c></param>
    /// <param name="neighbors"><c>ip neigh show</c>, for the default gateways' MAC addresses.</param>
    public static List<HostInterface> OnLinux(
        IEnumerable<string> addresses, IEnumerable<string> macs, IEnumerable<string> vlans, IEnumerable<string> routes, IReadOnlyList<string> neighbors)
    {
        var macOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parts in macs.Select(l => l.Split(' ', 2, StringSplitOptions.TrimEntries)))
        {
            if (parts.Length == 2 && Mac(parts[1]) is { } mac)
            {
                macOf[parts[0]] = mac;
            }
        }

        var vlanOf = Vlans(vlans);
        var gatewayOf = Gateways(routes, neighbors);
        var found = new Dictionary<string, List<HostInterfaceAddress>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var line in addresses)
        {
            // "2: eth0    inet 10.0.0.5/24 brd 10.0.0.255 scope global eth0 ..." (inet6 for IPv6).
            var columns = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            var name = columns.Length >= 4 ? Name(columns[1]) : "";
            if (name.Length is 0 or > HostInterface.NameMaxLength || Internal().IsMatch(name) || columns[2] is not ("inet" or "inet6")
                || columns.Contains("temporary") || Address(columns[3]) is not { } address)
            {
                continue;
            }

            if (!found.TryGetValue(name, out var list))
            {
                found[name] = list = [];
                order.Add(name);
            }

            Add(list, address);
        }

        return [.. order.Take(HostInterface.MaxPerHost).Select(name =>
            new HostInterface(name, macOf.GetValueOrDefault(name), null, vlanOf.TryGetValue(name, out var id) ? id : null, found[name], gatewayOf.GetValueOrDefault(name)))];
    }

    /// <summary>The default gateway's MAC address by interface: "default via 10.0.0.1 dev eth0 ...", then "10.0.0.1 dev eth0 lladdr aa:... REACHABLE".</summary>
    private static Dictionary<string, string> Gateways(IEnumerable<string> routes, IReadOnlyList<string> neighbors)
    {
        var gateways = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var route in routes.Select(l => DefaultRoute().Match(l)).Where(m => m.Success))
        {
            var (via, device) = (route.Groups["via"].Value, route.Groups["dev"].Value);
            var mac = neighbors
                .Where(l => l.StartsWith(via + " ", StringComparison.Ordinal) && l.Contains($" dev {device} ", StringComparison.Ordinal))
                .Select(l => InternalScan.ParseNeighborLine(l).Mac).FirstOrDefault(m => m is not null);
            if (mac is not null)
            {
                gateways.TryAdd(device, mac);
            }
        }

        return gateways;
    }

    /// <summary>
    /// VLAN tags by interface name, from "5: eth0.20@eth0: ... master br20 ... vlan protocol 802.1Q id 20 ..." lines.
    /// A bridge gets the tag of the VLAN interface in it, when it has just one.
    /// </summary>
    internal static Dictionary<string, int> Vlans(IEnumerable<string> lines)
    {
        var vlans = new Dictionary<string, int>(StringComparer.Ordinal);
        var bridged = new List<(string Bridge, int Id)>();
        foreach (var line in lines)
        {
            var columns = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (columns.Length < 2 || VlanId().Match(line) is not { Success: true } match || Vlan(match.Groups["id"].Value) is not { } id)
            {
                continue;
            }

            vlans[Name(columns[1])] = id;
            if (Array.IndexOf(columns, "master") is var index and >= 0 && index + 1 < columns.Length)
            {
                bridged.Add((columns[index + 1], id));
            }
        }

        foreach (var bridge in bridged.GroupBy(b => b.Bridge).Where(g => g.Count() == 1))
        {
            vlans.TryAdd(bridge.Key, bridge.First().Id);
        }

        return vlans;
    }

    /// <summary>A Windows host's network adapters that have an address.</summary>
    /// <param name="netAdapters">Their names and VLANs; empty before Windows 8 and Server 2012, when their descriptions are used.</param>
    /// <param name="reachedAt">What NKeeper connected to.</param>
    public static List<HostInterface> OnWindows(IEnumerable<WindowsAdapter> adapters, IEnumerable<NetAdapter> netAdapters, IEnumerable<NetNeighbor> netNeighbors, string reachedAt)
    {
        var interfaces = new List<HostInterface>();
        var byIndex = netAdapters.Where(a => a.Index is not null).DistinctBy(a => a.Index).ToDictionary(a => a.Index!.Value);
        var neighbors = netNeighbors.ToList();
        foreach (var (index, ips, subnets, rawMac, description, gateways) in adapters)
        {
            var known = index is { } i0 ? byIndex.GetValueOrDefault(i0) : null;
            var name = InventoryText.TrimToNull(known?.Name) ?? InventoryText.TrimToNull(description);
            if (name is not null && InternalOnWindows().IsMatch(name))
            {
                continue;
            }

            // A temporary IPv6 address is a /128 beside the adapter's lasting one.
            var lasting = ips.Where((ip, n) => ip.Contains(':', StringComparison.Ordinal) && Address(ip) is not null && Prefix(subnets.ElementAtOrDefault(n)) is < 128).Any();
            var addresses = new List<HostInterfaceAddress>();
            for (var i = 0; i < ips.Length; i++)
            {
                var prefix = Prefix(subnets.ElementAtOrDefault(i));
                if (!(prefix == 128 && lasting) && Address(prefix is null ? ips[i] : $"{ips[i]}/{prefix}") is { } address)
                {
                    Add(addresses, address);
                }
            }

            if (addresses.Count > 0 && interfaces.Count < HostInterface.MaxPerHost)
            {
                var gateway = neighbors.Where(n => n.Index == index && gateways.Contains(n.Ip)).Select(n => Mac(n.Mac)).FirstOrDefault(m => m is not null);
                interfaces.Add(new HostInterface(name?[..Math.Min(name.Length, HostInterface.NameMaxLength)], Mac(rawMac), null, known?.VlanId is >= 1 and <= 4094 ? known.VlanId : null, addresses, gateway));
            }
        }

        // Windows doesn't say which address the connection arrived on: with a single IPv4 address, that one.
        var ipv4 = interfaces.SelectMany(i => i.Addresses).Select(a => HostInterfaces.Ip(a.Address)).Where(a => !a.Contains(':', StringComparison.Ordinal)).ToList();
        return WithNat(interfaces, reachedAt, ipv4.Count == 1 ? ipv4[0] : null);
    }

    /// <summary>"255.255.255.0" (IPv4) or "64" (IPv6) as a prefix length.</summary>
    internal static int? Prefix(string? subnet)
    {
        if (int.TryParse(subnet, NumberStyles.None, CultureInfo.InvariantCulture, out var length))
        {
            return length;
        }

        if (subnet is null || !IPAddress.TryParse(subnet, out var mask) || mask.AddressFamily != AddressFamily.InterNetwork)
        {
            return null;
        }

        var bits = mask.GetAddressBytes().Aggregate(0u, (all, b) => (all << 8) | b);
        var ones = System.Numerics.BitOperations.PopCount(bits);
        // Only a run of ones is a prefix.
        return ones > 0 && bits == uint.MaxValue << (32 - ones) ? ones : null;
    }

    /// <summary>
    /// The network cards in a Proxmox VM's or container's configuration, from its "netN:" and "ipconfigN:"
    /// lines joined by ';'. For a VM: <c>net0: virtio=BC:24:11:00:00:01,bridge=vmbr0,tag=20</c>, with its
    /// cloud-init <c>ipconfig0: ip=10.0.0.5/24</c>; for a container: <c>net0: name=eth0,hwaddr=...,ip=...,tag=20</c>.
    /// </summary>
    /// <param name="bridges">The node's bridges, for cards without a tag of their own; null when they aren't known.</param>
    public static List<HostInterface> OnProxmox(string? lines, BridgeVlans? bridges)
    {
        var settings = (lines ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split(':', 2, StringSplitOptions.TrimEntries))
            .Where(l => l.Length == 2)
            .DistinctBy(l => l[0])
            .ToDictionary(
                l => l[0],
                l => l[1].Split(',', StringSplitOptions.TrimEntries).Select(o => o.Split('=', 2)).Where(o => o.Length == 2).DistinctBy(o => o[0]).ToDictionary(o => o[0], o => o[1], StringComparer.Ordinal),
                StringComparer.Ordinal);

        var interfaces = new List<HostInterface>();
        foreach (var (key, card) in settings.Where(s => NetKey().IsMatch(s.Key)).OrderBy(s => int.Parse(s.Key.AsSpan(3), CultureInfo.InvariantCulture)))
        {
            var addresses = new List<HostInterfaceAddress>();
            foreach (var source in new[] { card, settings.GetValueOrDefault("ipconfig" + key[3..]) })
            {
                foreach (var option in new[] { "ip", "ip6" })
                {
                    // "dhcp", "auto" and "manual" aren't addresses.
                    if (source?.GetValueOrDefault(option) is { } value && Address(value) is { } address)
                    {
                        Add(addresses, address);
                    }
                }
            }

            // A VM's card is written as its model and MAC address; its own system names it.
            var mac = Mac(card.GetValueOrDefault("hwaddr")) ?? card.Values.Select(Mac).FirstOrDefault(m => m is not null);
            interfaces.Add(new HostInterface(InventoryText.TrimToNull(card.GetValueOrDefault("name")), mac, null, Vlan(card.GetValueOrDefault("tag")) ?? bridges?.Of(null, card.GetValueOrDefault("bridge")), addresses));
        }

        return Known(interfaces);
    }

    /// <summary>A libvirt VM's network cards.</summary>
    /// <param name="macs">Every card's MAC address.</param>
    /// <param name="addresses">"mac=address/prefix," pairs, from DHCP leases and the ARP table.</param>
    /// <param name="vlans">"mac=tag," pairs, from the VM's definition (Open vSwitch networks).</param>
    /// <param name="ports">"mac=port|bridge," pairs: each card's port on the host, and the bridge it's on.</param>
    public static List<HostInterface> OnLibvirt(IReadOnlyList<string> macs, string? addresses, string? vlans, string? ports, BridgeVlans bridges)
    {
        var links = Pairs(ports).Select(p => (p.Mac, Parts: p.Value.Split('|'))).Where(p => p.Parts.Length == 2).ToList();
        var ips = Pairs(addresses).ToList();
        var tags = Pairs(vlans).ToList();
        return Known([.. macs.Select(mac =>
        {
            var list = new List<HostInterfaceAddress>();
            foreach (var address in ips.Where(p => p.Mac == mac).Select(p => Address(WithoutZeroPrefix(p.Value))).OfType<string>())
            {
                Add(list, address);
            }

            return new HostInterface(null, mac, null,
                tags.Where(t => t.Mac == mac).Select(t => Vlan(t.Value)).FirstOrDefault()
                    ?? links.Where(l => l.Mac == mac).Select(l => bridges.Of(l.Parts[0], l.Parts[1])).FirstOrDefault(),
                list);
        })]);
    }

    /// <summary>libvirt writes addresses from the ARP table, whose prefix it doesn't know, as "10.0.0.5/0".</summary>
    private static string WithoutZeroPrefix(string address) => address.EndsWith("/0", StringComparison.Ordinal) ? address[..^2] : address;

    private static IEnumerable<(string Mac, string Value)> Pairs(string? list) =>
        (list ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Split('=', 2))
            .Where(p => p.Length == 2 && Mac(p[0]) is not null)
            .Select(p => (Mac(p[0])!, p[1]));

    /// <summary>
    /// Records the address NKeeper reached the host on as its interface's NAT address, when the host has no
    /// such address itself: something in between (a site's firewall) translates it.
    /// </summary>
    /// <param name="reachedAt">What NKeeper connected to: an address, or a hostname (which says nothing).</param>
    /// <param name="arrivedAt">The host's own address the connection arrived on.</param>
    public static List<HostInterface> WithNat(IReadOnlyList<HostInterface> interfaces, string reachedAt, string? arrivedAt)
    {
        if (arrivedAt is null || !NetworkAddress.TryNormalizeIp(reachedAt, out var outside) || IPAddress.IsLoopback(IPAddress.Parse(outside))
            || interfaces.Any(i => i.Addresses.Any(a => HostInterfaces.Ip(a.Address) == outside)))
        {
            return [.. interfaces];
        }

        return [.. interfaces.Select(i => i with
        {
            Addresses = [.. i.Addresses.Select(a => HostInterfaces.Ip(a.Address) == arrivedAt ? a with { NatAddress = outside } : a)],
        })];
    }

    /// <summary>All of a VM's cards, or none when nothing is known of them beyond their MAC addresses.</summary>
    private static List<HostInterface> Known(List<HostInterface> interfaces) =>
        interfaces.Any(i => i.VlanId is not null || i.Addresses.Count > 0) ? [.. interfaces.Take(HostInterface.MaxPerHost)] : [];

    private static void Add(List<HostInterfaceAddress> list, string address)
    {
        if (list.Count < HostInterface.MaxAddresses && !list.Any(a => HostInterfaces.Ip(a.Address) == HostInterfaces.Ip(address)))
        {
            list.Add(new HostInterfaceAddress(address));
        }
    }

    /// <summary>An address worth recording, or null for loopback and link-local ones.</summary>
    private static string? Address(string value)
    {
        if (!NetworkAddress.TryNormalizeInterfaceAddress(value, out var normalized))
        {
            return null;
        }

        var ip = IPAddress.Parse(HostInterfaces.Ip(normalized));
        return IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || normalized.StartsWith("169.254.", StringComparison.Ordinal) ? null : normalized;
    }

    private static string? Mac(string? value) =>
        value is not null && NetworkAddress.TryNormalizeMac(value, out var mac) && mac != "00:00:00:00:00:00" ? mac : null;

    internal static int? Vlan(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id is >= 1 and <= 4094 ? id : null;

    /// <summary>"eth0.20@eth0:" → "eth0.20".</summary>
    private static string Name(string column) => column.TrimEnd(':').Split('@')[0];

    /// <summary>Loopback, and what Docker, Podman, Kubernetes, LXC, libvirt and Proxmox set up for themselves.</summary>
    [GeneratedRegex("^(lo$|docker|br-[0-9a-f]{12}$|virbr|veth|vnet|tap|fwbr|fwpr|fwln|cni|flannel|cali|cilium|kube|podman|lxcbr|lxdbr)")]
    private static partial Regex Internal();

    /// <summary>The internal switches of Hyper-V, WSL and Windows containers.</summary>
    [GeneratedRegex(@"^vEthernet \((Default Switch|WSL|nat\)|HNS|HvsiIcs)", RegexOptions.IgnoreCase)]
    private static partial Regex InternalOnWindows();

    [GeneratedRegex(@"^default via (?<via>[0-9.]+) dev (?<dev>\S+)")]
    private static partial Regex DefaultRoute();

    [GeneratedRegex(@"\bvlan protocol \S+ id (?<id>\d+)")]
    private static partial Regex VlanId();

    [GeneratedRegex(@"^net\d{1,3}$")]
    private static partial Regex NetKey();
}
