using System.Globalization;
using System.Net;

namespace NKeeper.Api.Inventory.Scanning;

/// <summary>
/// The networks whose connections scans record for the dependency map (Settings ▸ Limits), e.g.
/// <c>10.0.0.0/8, 192.168.0.0/16</c>: a connection to an address outside all of them (a server on the
/// internet, say) isn't recorded. None means every connection is recorded.
/// </summary>
internal static class ConnectionNetworks
{
    /// <summary>The most networks the setting may list.</summary>
    public const int MaxNetworks = 64;

    private static readonly char[] Separators = [',', ';', ' ', '\t', '\r', '\n'];

    /// <summary>
    /// Reads networks typed by an administrator: CIDR ranges, or single addresses (a /32 or /128),
    /// separated by commas, spaces or new lines. A range with host bits set (10.1.2.3/8) means its
    /// network (10.0.0.0/8). Returns false, with a message naming the entry, for anything else.
    /// </summary>
    public static bool TryParse(string? text, out List<IPNetwork> networks, out string? error)
    {
        networks = [];
        error = null;
        foreach (var entry in (text ?? string.Empty).Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!TryParseOne(entry, out var network))
            {
                error = $"“{entry}” isn't a network. Enter networks in CIDR form, such as 10.0.0.0/8 or 192.168.1.0/24, separated by commas.";
                return false;
            }

            if (!networks.Contains(network))
            {
                networks.Add(network);
            }
        }

        if (networks.Count > MaxNetworks)
        {
            error = $"List at most {MaxNetworks} networks.";
            return false;
        }

        return true;
    }

    /// <summary>The saved setting's networks (saved ones are always valid; anything else is skipped).</summary>
    public static List<IPNetwork> Parse(string? text) =>
        [.. (text ?? string.Empty).Split(Separators, StringSplitOptions.RemoveEmptyEntries)
            .Select(e => TryParseOne(e, out var n) ? n : (IPNetwork?)null)
            .OfType<IPNetwork>()
            .Distinct()];

    /// <summary>The networks as they're saved and shown: "10.0.0.0/8, 192.168.0.0/16"; null for none.</summary>
    public static string? Format(IReadOnlyCollection<IPNetwork> networks) =>
        networks.Count == 0 ? null : string.Join(", ", networks.Select(n => n.ToString()));

    /// <summary>Whether a connection to this address is recorded: always when no networks are set.</summary>
    public static bool Includes(IReadOnlyCollection<IPNetwork> networks, string address)
    {
        if (networks.Count == 0)
        {
            return true;
        }

        if (!IPAddress.TryParse(address, out var ip))
        {
            return false;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        return networks.Any(n => n.Contains(ip));
    }

    private static bool TryParseOne(string entry, out IPNetwork network)
    {
        network = default;
        var slash = entry.IndexOf('/', StringComparison.Ordinal);
        var addressText = slash < 0 ? entry : entry[..slash];
        if (!NetworkAddress.TryNormalizeIp(addressText, out var normalized))
        {
            return false;
        }

        var address = IPAddress.Parse(normalized);
        var bits = address.GetAddressBytes().Length * 8;
        var prefix = bits;
        if (slash >= 0 && (!int.TryParse(entry.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out prefix) || prefix > bits))
        {
            return false;
        }

        // Clear the host bits, so 10.1.2.3/8 is 10.0.0.0/8.
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var keep = Math.Clamp(prefix - (i * 8), 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - keep));
        }

        network = new IPNetwork(new IPAddress(bytes), prefix);
        return true;
    }
}
