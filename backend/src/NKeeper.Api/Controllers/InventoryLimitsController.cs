using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NKeeper.Api.Auditing;
using NKeeper.Api.Contracts.Settings;
using NKeeper.Api.Inventory.Scanning;
using NKeeper.Api.Security;
using NKeeper.Infrastructure.Identity;
using NKeeper.Infrastructure.Inventory;
using NKeeper.Infrastructure.Persistence;

namespace NKeeper.Api.Controllers;

/// <summary>
/// How much a host may hold, how scans pre-select what they find and which connections they record, and the disk space folder downloads leave free.
/// Everyone signed in reads them (the host editor and scans follow them); administrators change them on the Settings page.
/// </summary>
[ApiController]
[Authorize]
public sealed class InventoryLimitsController(NKeeperDbContext db, TimeProvider timeProvider) : ControllerBase
{
    [HttpGet("api/settings/limits")]
    public async Task<InventoryLimitsResponse> Get(CancellationToken cancellationToken) =>
        InventoryLimitsResponse.From(await InventoryLimits.ReadAsync(db, cancellationToken));

    [HttpPut("api/admin/limits")]
    [Authorize(Roles = SystemRoles.Administrator)]
    [Audit("settings.limits", AuditTarget.None)]
    [ProducesResponseType<InventoryLimitsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<InventoryLimitsResponse>> Save(InventoryLimitsRequest request, CancellationToken cancellationToken)
    {
        var limits = await db.InventoryLimits.FirstOrDefaultAsync(l => l.Id == InventoryLimits.SingletonId, cancellationToken);

        // A mistyped tag would quietly match nothing, so a new one has to be one the hosts have.
        var locationTags = InventoryLimits.SplitTagNames(request.LocationTags);
        var added = locationTags.Except(limits?.LocationTagNames() ?? [], StringComparer.OrdinalIgnoreCase).ToList();
        if (added.Count > 0)
        {
            var used = (await db.HostTags.Select(t => t.Name).Distinct().ToListAsync(cancellationToken)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (added.FirstOrDefault(t => !used.Contains(t)) is { } unknown)
            {
                ModelState.AddModelError(nameof(request.LocationTags), $"No host has a tag named “{unknown}”.");
                return ValidationProblem(ModelState);
            }
        }

        if (limits is null)
        {
            limits = new InventoryLimits();
            db.InventoryLimits.Add(limits);
        }

        limits.MaxServicesPerHost = request.MaxServicesPerHost;
        limits.MaxCredentialsPerHost = request.MaxCredentialsPerHost;
        limits.MaxTagsPerHost = request.MaxTagsPerHost;
        limits.ScanUsersPreselectedUpTo = request.ScanUsersPreselectedUpTo;
        limits.ZipReserveGigabytes = request.ZipReserveGigabytes;
        limits.BulkScanParallel = request.BulkScanParallel;
        limits.BulkRdpScanParallel = request.BulkRdpScanParallel;
        // Validation already parsed them; saved tidy, e.g. "10.0.0.0/8, 192.168.0.0/16".
        limits.ConnectionNetworks = ConnectionNetworks.Format(ConnectionNetworks.Parse(request.ConnectionNetworks));
        limits.LocationTags = locationTags.Count == 0 ? null : string.Join(", ", locationTags);
        limits.UpdatedAtUtc = timeProvider.GetUtcNow();
        limits.UpdatedByUserId = User.GetUserId();
        await db.SaveChangesAsync(cancellationToken);
        return InventoryLimitsResponse.From(limits);
    }
}
