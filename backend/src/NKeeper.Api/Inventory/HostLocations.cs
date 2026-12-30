using System.Net;
using System.Net.Sockets;
using NKeeper.Api.Inventory.Scanning;
using NKeeper.Infrastructure.Inventory;

namespace NKeeper.Api.Inventory;

/// <summary>Whether two hosts are at the same place, so an IP address there means the same machine.</summary>
internal enum Place
{
    Unknown,
    Same,
    Different,
}

/// <summary>
/// Tells sites that use the same IP addresses apart. The tags chosen in Settings ▸ Limits say where a host
/// is; where they don't, the MAC address of its network's gateway does: two networks can both have a
/// 192.168.1.1, but not (usually) the same router. The browser's locations.ts goes by the same rules.
/// </summary>
/// <param name="usesTags">Whether location tags are set: an address is then only unique within a location.</param>
internal sealed class HostLocations(bool usesTags)
{
    public static readonly HostLocations None = new(false);

    public bool UsesTags => usesTags;

    /// <param name="address">The address in question, for comparing the gateways of that network.</param>
    public static Place Compare(GuestMatcher.Candidate a, GuestMatcher.Candidate b, string? address = null)
    {
        var tags = CompareTags(a.LocationTags ?? [], b.LocationTags ?? []);
        if (tags != Place.Unknown)
        {
            return tags;
        }

        if (Gateways(a).Intersect(Gateways(b)).Any())
        {
            return Place.Same;
        }

        return address is not null && GatewayAt(a, address) is not null && GatewayAt(b, address) is not null ? Place.Different : Place.Unknown;
    }

    /// <summary>
    /// Different when a tag both have differs; the same when every location tag either has is one both share.
    /// A host with only one of two tags may be anywhere within it.
    /// </summary>
    internal static Place CompareTags(IReadOnlyList<(string Name, string Value)> a, IReadOnlyList<(string Name, string Value)> b)
    {
        var (first, second) = (a.ToLookup(t => t.Name, t => t.Value, StringComparer.OrdinalIgnoreCase), b.ToLookup(t => t.Name, t => t.Value, StringComparer.OrdinalIgnoreCase));
        var (shared, partial) = (false, false);
        foreach (var name in a.Concat(b).Select(t => t.Name).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!first.Contains(name) || !second.Contains(name))
            {
                partial = true;
            }
            else if (first[name].Intersect(second[name], StringComparer.OrdinalIgnoreCase).Any())
            {
                shared = true;
            }
            else
            {
                return Place.Different;
            }
        }

        return shared && !partial ? Place.Same : Place.Unknown;
    }

    /// <summary>
    /// Each host's location tags, its own or inherited from the host it runs on (as the browser's
    /// inheritance.ts works them out: the nearest host with a tag of that name decides).
    /// </summary>
    public static IReadOnlyList<(string Name, string Value)> Effective(
        Guid id, IReadOnlyCollection<string> names, Func<Guid, (Guid? Hypervisor, IReadOnlyList<HostTag> Tags)?> find)
    {
        var result = new List<(string, string)>();
        var decided = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<Guid>();
        for (Guid? current = id; current is { } hostId && seen.Add(hostId) && find(hostId) is { } host; current = host.Hypervisor)
        {
            var here = host.Tags.Where(t => names.Contains(t.Name, StringComparer.OrdinalIgnoreCase)).ToList();
            result.AddRange(here.Where(t => t.Value.Length > 0 && !decided.Contains(t.Name) && (hostId == id || t.Inheritable)).Select(t => (t.Name, t.Value)));
            decided.UnionWith(here.Select(t => t.Name));
        }

        return result;
    }

    public static IEnumerable<string> Macs(GuestMatcher.Candidate host) =>
        new[] { host.MacAddress }.Concat((host.Interfaces ?? []).Select(i => i.MacAddress)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>The addresses a host has on its own networks: its main one, and its interfaces'.</summary>
    public static bool HasAddress(GuestMatcher.Candidate host, string ip) =>
        host.IpAddress == ip || (host.Interfaces ?? []).Any(i => i.Addresses.Any(a => HostInterfaces.Ip(a.Address) == ip));

    private static HashSet<string> Gateways(GuestMatcher.Candidate host) =>
        [.. (host.Interfaces ?? []).Select(i => i.GatewayMac).OfType<string>().Where(IsOnesOwn)];

    private static string? GatewayAt(GuestMatcher.Candidate host, string address) =>
        (host.Interfaces ?? []).FirstOrDefault(i => i.GatewayMac is { } mac && IsOnesOwn(mac) && i.Addresses.Any(a => Contains(a.Address, address)))?.GatewayMac;

    /// <summary>
    /// The start of MAC addresses that redundant gateways share by design, the same at every site: VRRP, HSRP,
    /// GLBP, and the virtual ones of FortiGate, Palo Alto and Check Point clusters, Arista, Cumulus and NSX.
    /// </summary>
    private static readonly string[] SharedMacs =
    [
        "00:00:5E:00:01:", "00:00:5E:00:02:", "00:00:0C:07:AC:", "00:00:0C:9F:F", "00:05:73:A0:", "00:07:B4:", "00:09:0F:09:", "E0:23:FF:FC:",
        "00:1B:17:00:01:", "00:1C:7F:00:", "00:1C:73:00:00:", "44:38:39:FF:", "44:39:39:FF:", "02:50:56:56:44:52",
    ];

    /// <summary>Whether a gateway's MAC address belongs to one router, so it identifies its network.</summary>
    internal static bool IsOnesOwn(string mac) => !SharedMacs.Any(s => mac.StartsWith(s, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether an address is in the network of an interface's address; a /24 (or /64) when its prefix isn't known.</summary>
    internal static bool Contains(string interfaceAddress, string address)
    {
        var parts = interfaceAddress.Split('/');
        if (!IPAddress.TryParse(parts[0], out var own) || !IPAddress.TryParse(address, out var other) || own.AddressFamily != other.AddressFamily)
        {
            return false;
        }

        var prefix = parts.Length > 1 ? int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : own.AddressFamily == AddressFamily.InterNetwork ? 24 : 64;
        return new IPNetwork(Masked(own, prefix), prefix).Contains(other);
    }

    private static IPAddress Masked(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var bits = Math.Clamp(prefix - (i * 8), 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - bits));
        }

        return new IPAddress(bytes);
    }
}
