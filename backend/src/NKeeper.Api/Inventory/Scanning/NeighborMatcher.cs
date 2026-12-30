using NKeeper.Api.Contracts.Inventory;

namespace NKeeper.Api.Inventory.Scanning;

/// <summary>
/// Matches the machines in a scanned host's neighbour (ARP/NDP) table to NKeeper hosts: each is the
/// host with its MAC address, else the one with its IP address, else — when nothing matches — a host
/// that could be added for it. This fills in the network from what the host already knows, without a
/// scan that touches every address.
/// </summary>
internal static class NeighborMatcher
{
    /// <summary>
    /// Neighbours are on the scanned host's own network, so hosts at another location that happen to have
    /// the same address aren't them; and when it can't be told which of several hosts one is, that's said
    /// instead of guessing.
    /// </summary>
    /// <param name="scannedHostId">The host whose table this is.</param>
    /// <param name="scannedHostName">Named in a new host's description.</param>
    public static List<ScannedNeighbor> Match(
        Guid scannedHostId, string scannedHostName, IReadOnlyList<ScannedNeighbor> neighbors, IReadOnlyList<GuestMatcher.Candidate> hosts, HostLocations locations)
    {
        var scanned = hosts.FirstOrDefault(h => h.Id == scannedHostId);
        var others = hosts.Where(h => h.Id != scannedHostId).ToList();
        var byMac = others.SelectMany(h => HostLocations.Macs(h).Select(m => (Mac: m, Host: h))).ToLookup(p => p.Mac, p => p.Host, StringComparer.OrdinalIgnoreCase);
        var byIp = others
            .SelectMany(h => (h.Interfaces ?? []).SelectMany(i => i.Addresses).Select(a => HostInterfaces.Ip(a.Address)).Append(h.IpAddress).OfType<string>().Distinct().Select(ip => (Ip: ip, Host: h)))
            .ToLookup(p => p.Ip, p => p.Host, StringComparer.OrdinalIgnoreCase);

        return [.. neighbors.Select(neighbor =>
        {
            Place At(GuestMatcher.Candidate h) => scanned is null ? Place.Unknown : HostLocations.Compare(scanned, h, neighbor.IpAddress);

            // A copied VM keeps its MAC address, so one at another location is another machine.
            var macs = neighbor.MacAddress is null ? [] : byMac[neighbor.MacAddress].Where(h => !(h.IsVirtualMachine && At(h) == Place.Different)).ToList();
            var addresses = byIp[neighbor.IpAddress].Where(h => At(h) != Place.Different).ToList();
            foreach (var (by, found) in new[] { ("mac", macs), ("ip", addresses) })
            {
                var here = found.Where(h => At(h) == Place.Same).ToList();
                // With location tags set, an address alone says nothing about a host whose location isn't known,
                // unless neither has one: then it's as without the setting.
                var sure = here.Count > 0 ? here
                    : by == "ip" && locations.UsesTags ? found.Where(h => h.LocationTags is not { Count: > 0 } && scanned?.LocationTags is not { Count: > 0 }).ToList()
                    : found;
                if (sure.Count == 1)
                {
                    return neighbor with { HostId = sure[0].Id, HostName = sure[0].Name, MatchedBy = by };
                }

                if (found.Count > 0)
                {
                    return neighbor with
                    {
                        Note = sure.Count > 1
                            ? $"{Names(sure)} have this {(by == "mac" ? "MAC" : "IP")} address, so it can't be told which it is."
                            : $"{Names(found)} {(found.Count == 1 ? "has" : "have")} this IP address, but it isn't known whether at the same location. Give both hosts their location tags.",
                    };
                }
            }

            return neighbor with { NewHost = Propose(neighbor, scannedHostName) };
        })];
    }

    private static string Names(List<GuestMatcher.Candidate> hosts) =>
        string.Join(", ", hosts.Take(3).Select(h => $"“{h.Name}”")) + (hosts.Count > 3 ? $" and {hosts.Count - 3} more" : "");

    /// <summary>The host to add for an unknown neighbour: named by its address, with its IP and MAC.</summary>
    private static ProposedHost Propose(ScannedNeighbor neighbor, string scannedHostName) =>
        new(neighbor.IpAddress, null, neighbor.IpAddress, neighbor.MacAddress, $"Seen in {scannedHostName}’s neighbour table.");
}
