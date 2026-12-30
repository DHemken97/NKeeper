using NKeeper.Api.Contracts.Inventory;
using NKeeper.Infrastructure.Inventory;

namespace NKeeper.Api.Inventory;

/// <summary>Converts and combines hosts' network interfaces.</summary>
internal static class HostInterfaces
{
    /// <summary>Validated interfaces in normal form, without empty ones and repeated addresses.</summary>
    public static List<HostInterface> FromRequest(IEnumerable<HostInterfaceRequest> interfaces) =>
        [.. interfaces
            .Select(i => new HostInterface(
                InventoryText.TrimToNull(i.Name),
                NetworkAddress.TryNormalizeMac(i.MacAddress ?? "", out var mac) ? mac : null,
                InventoryText.TrimToNull(i.NetworkName),
                i.VlanId,
                [.. i.Addresses
                    .Select(a => NetworkAddress.TryNormalizeInterfaceAddress(a.Address ?? "", out var address)
                        ? new HostInterfaceAddress(address, NetworkAddress.TryNormalizeIp(a.NatAddress ?? "", out var nat) ? nat : null)
                        : null)
                    .OfType<HostInterfaceAddress>()
                    .DistinctBy(a => Ip(a.Address))],
                NetworkAddress.TryNormalizeMac(i.GatewayMac ?? "", out var gateway) ? gateway : null))
            .Where(i => i.Name is not null || i.MacAddress is not null || i.NetworkName is not null || i.VlanId is not null || i.Addresses.Count > 0)];

    public static IReadOnlyList<HostInterfaceResponse> ToResponse(IReadOnlyList<HostInterface> interfaces) =>
        [.. interfaces.Select(i => new HostInterfaceResponse(
            i.Name, i.MacAddress, i.NetworkName, i.VlanId, [.. i.Addresses.Select(a => new HostInterfaceAddressResponse(a.Address, a.NatAddress))], i.GatewayMac))];

    public static List<HostInterface> FromResponse(IEnumerable<HostInterfaceResponse> interfaces) =>
        [.. interfaces.Select(i => new HostInterface(
            i.Name, i.MacAddress, i.NetworkName, i.VlanId, [.. i.Addresses.Select(a => new HostInterfaceAddress(a.Address, a.NatAddress))], i.GatewayMac))];

    /// <summary>
    /// A VM's interfaces with what its hypervisor knows of them, matched by MAC address. The hypervisor
    /// decides the VLAN (the VM can't see it). Its addresses only fill in an interface that has none: they
    /// may be old leases, and the VM's own are better.
    /// </summary>
    public static List<HostInterface> WithHypervisors(IReadOnlyList<HostInterface> current, IReadOnlyList<HostInterface> found) =>
        Combine(current, found, (own, seen) => own with
        {
            Name = own.Name ?? seen.Name,
            VlanId = seen.VlanId ?? own.VlanId,
            Addresses = own.Addresses.Count > 0 ? own.Addresses : seen.Addresses,
        });

    /// <summary>The interfaces of two hosts that are the same machine: the first's, filled in from the second's.</summary>
    public static List<HostInterface> Merge(IReadOnlyList<HostInterface> kept, IReadOnlyList<HostInterface> other) =>
        Combine(kept, other, (own, seen) => own with
        {
            Name = own.Name ?? seen.Name,
            MacAddress = own.MacAddress ?? seen.MacAddress,
            NetworkName = own.NetworkName ?? seen.NetworkName,
            VlanId = own.VlanId ?? seen.VlanId,
            GatewayMac = own.GatewayMac ?? seen.GatewayMac,
            Addresses =
            [
                .. own.Addresses.Select(a => a with { NatAddress = a.NatAddress ?? seen.Addresses.FirstOrDefault(s => Ip(s.Address) == Ip(a.Address))?.NatAddress }),
                .. seen.Addresses.Where(s => !own.Addresses.Any(a => Ip(a.Address) == Ip(s.Address))),
            ],
        });

    public static bool Same(IReadOnlyList<HostInterface> a, IReadOnlyList<HostInterface> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First with { Addresses = p.Second.Addresses } == p.Second && p.First.Addresses.SequenceEqual(p.Second.Addresses));

    private static List<HostInterface> Combine(
        IReadOnlyList<HostInterface> current, IReadOnlyList<HostInterface> found, Func<HostInterface, HostInterface, HostInterface> fill)
    {
        var result = current.ToList();
        var taken = new HashSet<int>();
        foreach (var seen in found)
        {
            var index = Find(result, taken, seen);
            if (index >= 0)
            {
                result[index] = fill(result[index], seen);
                taken.Add(index);
            }
            else if (result.Count < HostInterface.MaxPerHost)
            {
                taken.Add(result.Count);
                result.Add(seen);
            }
        }

        // Filled in from two places, one can be over the limit.
        return [.. result.Select(i => i.Addresses.Count > HostInterface.MaxAddresses ? i with { Addresses = [.. i.Addresses.Take(HostInterface.MaxAddresses)] } : i)];
    }

    /// <summary>
    /// The interface with the same name and MAC address (a VLAN interface shares its parent's MAC), else
    /// with the same MAC address, else with the same name where one of them has no MAC address.
    /// </summary>
    private static int Find(List<HostInterface> interfaces, HashSet<int> taken, HostInterface seen)
    {
        bool SameName(HostInterface i) => seen.Name is not null && string.Equals(i.Name, seen.Name, StringComparison.Ordinal);
        bool SameMac(HostInterface i) => seen.MacAddress is not null && i.MacAddress == seen.MacAddress;
        int First(Func<HostInterface, bool> matches)
        {
            for (var i = 0; i < interfaces.Count; i++)
            {
                if (!taken.Contains(i) && matches(interfaces[i]))
                {
                    return i;
                }
            }

            return -1;
        }

        var index = First(i => SameName(i) && SameMac(i));
        // Two named interfaces with one MAC address are different ones (eth0 and eth0.20).
        index = index >= 0 ? index : First(i => SameMac(i) && (seen.Name is null || i.Name is null));
        return index >= 0 ? index : First(i => SameName(i) && (seen.MacAddress is null || i.MacAddress is null));
    }

    /// <summary>The address without its prefix length.</summary>
    public static string Ip(string address) => address.Split('/')[0];
}
