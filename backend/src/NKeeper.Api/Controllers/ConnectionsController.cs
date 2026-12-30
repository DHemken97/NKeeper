using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NKeeper.Api.Access;
using NKeeper.Api.Auditing;
using NKeeper.Api.Inventory.Scanning;
using NKeeper.Infrastructure.Persistence;

namespace NKeeper.Api.Controllers;

/// <summary>An outgoing connection a host was seen making, as internal scans recorded it.</summary>
/// <param name="HostId">The host that made it (the client).</param>
/// <param name="TargetAddress">The IP address it connected to.</param>
/// <param name="Transport">"tcp" or "udp".</param>
/// <param name="Service">The port's well-known name, when it has one.</param>
/// <param name="TimesSeen">How many scans saw it.</param>
public sealed record HostConnectionResponse(
    Guid HostId,
    string TargetAddress,
    int Port,
    string Transport,
    string? Service,
    DateTimeOffset FirstSeenUtc,
    DateTimeOffset LastSeenUtc,
    int TimesSeen);

/// <summary>
/// The outgoing connections internal scans recorded (the dependency map's data), for the hosts the user
/// can see, and forgetting a host's.
/// </summary>
[ApiController]
[Authorize]
public sealed class ConnectionsController(HostAccess access, NKeeperDbContext db) : ControllerBase
{
    [HttpGet("api/connections")]
    [ProducesResponseType<List<HostConnectionResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<List<HostConnectionResponse>>> List(CancellationToken cancellationToken)
    {
        var visible = access.Visible(RequestUser.From(User)).Select(h => h.Id);
        var rows = await db.HostConnections.AsNoTracking()
            .Where(c => visible.Contains(c.HostId))
            .OrderBy(c => c.HostId).ThenBy(c => c.TargetAddress).ThenBy(c => c.Port)
            .ToListAsync(cancellationToken);
        return rows.Select(c => new HostConnectionResponse(
            c.HostId, c.TargetAddress, c.Port, c.Transport, ScanPorts.ServiceName(c.Port, c.Transport), c.FirstSeenUtc, c.LastSeenUtc, c.TimesSeen)).ToList();
    }

    /// <summary>Forgets every connection recorded for a host (after it was rebuilt or repurposed, say).</summary>
    [Audit("host.connections_forget")]
    [HttpDelete("api/hosts/{id:guid}/connections")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Forget(Guid id, CancellationToken cancellationToken)
    {
        switch (await access.GetPermissionAsync(id, RequestUser.From(User), cancellationToken))
        {
            case HostPermission.None:
                return NotFound();
            case HostPermission.Manage:
                await db.HostConnections.Where(c => c.HostId == id).ExecuteDeleteAsync(cancellationToken);
                return NoContent();
            default:
                throw new HostAccessDeniedException();
        }
    }
}
