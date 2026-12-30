using Microsoft.EntityFrameworkCore;
using NKeeper.Api.Contracts.Inventory;
using NKeeper.Infrastructure.Inventory;
using NKeeper.Infrastructure.Persistence;

namespace NKeeper.Api.Inventory;

/// <summary>Keeps the outgoing connections scans find (<see cref="HostConnection"/>), for the dependency map.</summary>
internal static class ConnectionStore
{
    /// <summary>
    /// Records each connection on its host: a new one is added, a known one gets its last-seen time and
    /// count updated. Connections a scan didn't see are kept: a scan only sees a moment of the host's
    /// traffic, so their last-seen time is what tells how current they are.
    /// </summary>
    /// <returns>How many connections were recorded.</returns>
    public static async Task<int> RecordAsync(
        NKeeperDbContext db, IReadOnlyCollection<(Guid HostId, ScannedConnection Connection)> connections, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (connections.Count == 0)
        {
            return 0;
        }

        var hostIds = connections.Select(c => c.HostId).Distinct().ToList();
        var existing = await db.HostConnections.Where(c => hostIds.Contains(c.HostId)).ToListAsync(cancellationToken);
        var known = existing.ToDictionary(c => (c.HostId, c.TargetAddress, c.Port, c.Transport));
        var counts = existing.GroupBy(c => c.HostId).ToDictionary(g => g.Key, g => g.Count());

        var recorded = 0;
        foreach (var (hostId, connection) in connections.DistinctBy(c => (c.HostId, c.Connection.TargetAddress, c.Connection.Port, c.Connection.Transport)))
        {
            if (known.TryGetValue((hostId, connection.TargetAddress, connection.Port, connection.Transport), out var row))
            {
                row.LastSeenUtc = now;
                row.TimesSeen++;
            }
            else if (counts.GetValueOrDefault(hostId) < HostConnection.MaxPerHost)
            {
                db.HostConnections.Add(new HostConnection
                {
                    HostId = hostId,
                    TargetAddress = connection.TargetAddress,
                    Port = connection.Port,
                    Transport = connection.Transport,
                    FirstSeenUtc = now,
                    LastSeenUtc = now,
                    TimesSeen = 1,
                });
                counts[hostId] = counts.GetValueOrDefault(hostId) + 1;
            }
            else
            {
                continue;
            }

            recorded++;
        }

        await db.SaveChangesAsync(cancellationToken);
        return recorded;
    }
}
