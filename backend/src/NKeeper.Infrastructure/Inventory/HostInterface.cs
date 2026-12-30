using System.Text.Json;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace NKeeper.Infrastructure.Inventory;

/// <summary>
/// One of a host's network interfaces (a NIC, bond, bridge or VLAN interface), the network it's on and
/// its addresses. These describe the host: NKeeper connects to <see cref="Host.IpAddress"/>.
/// Immutable: a host's list is replaced, never changed in place.
/// </summary>
/// <param name="Name">What the system calls it, e.g. "eth0"; null when only its hypervisor is known to have it.</param>
/// <param name="MacAddress">Normalized as AA:BB:CC:DD:EE:FF.</param>
/// <param name="NetworkName">The network it's on, as the users call it, e.g. "Office LAN".</param>
/// <param name="VlanId">Its 802.1Q VLAN tag, when it has one.</param>
/// <param name="GatewayMac">The MAC address of the network's default gateway, as a scan of the host found it: it tells networks with the same addresses apart.</param>
public sealed record HostInterface(string? Name, string? MacAddress, string? NetworkName, int? VlanId, IReadOnlyList<HostInterfaceAddress> Addresses, string? GatewayMac = null)
{
    public const int NameMaxLength = 128;
    public const int NetworkNameMaxLength = 100;

    /// <summary>The most interfaces a host can have, and addresses an interface can have.</summary>
    public const int MaxPerHost = 100;
    public const int MaxAddresses = 50;
}

/// <param name="Address">A normalized IPv4 or IPv6 address, with its prefix length when known: "10.0.0.5/24".</param>
/// <param name="NatAddress">The address it's reached on from elsewhere, when a firewall translates it (1:1 NAT).</param>
public sealed record HostInterfaceAddress(string Address, string? NatAddress = null);

/// <summary>Interfaces are stored with their host, as JSON: they're only ever read and written whole.</summary>
internal static class HostInterfacesConversion
{
    public static readonly ValueConverter<IReadOnlyList<HostInterface>, string> Converter = new(list => Write(list), json => Read(json));

    public static readonly ValueComparer<IReadOnlyList<HostInterface>> Comparer = new(
        (a, b) => Write(a ?? Array.Empty<HostInterface>()) == Write(b ?? Array.Empty<HostInterface>()),
        list => Write(list).GetHashCode(StringComparison.Ordinal),
        list => list);

    private static string Write(IReadOnlyList<HostInterface> list) => JsonSerializer.Serialize(list);

    private static List<HostInterface> Read(string json) => JsonSerializer.Deserialize<List<HostInterface>>(json) ?? [];
}
