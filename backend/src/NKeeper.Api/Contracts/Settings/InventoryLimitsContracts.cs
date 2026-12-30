using System.ComponentModel.DataAnnotations;
using NKeeper.Infrastructure.Inventory;

namespace NKeeper.Api.Contracts.Settings;

/// <summary>The limits in force (the defaults until an administrator saves some), and the most each may be raised to.</summary>
public sealed record InventoryLimitsResponse(
    int MaxServicesPerHost,
    int MaxCredentialsPerHost,
    int MaxTagsPerHost,
    int ScanUsersPreselectedUpTo,
    int ZipReserveGigabytes,
    int BulkScanParallel,
    int BulkRdpScanParallel,
    string? ConnectionNetworks,
    string? LocationTags,
    DateTimeOffset? UpdatedAtUtc)
{
    public int CeilingServices => InventoryLimits.CeilingServices;

    public int CeilingCredentials => InventoryLimits.CeilingCredentials;

    public int CeilingTags => InventoryLimits.CeilingTags;

    public int CeilingScanUsers => InventoryLimits.CeilingScanUsers;

    public int CeilingZipReserveGigabytes => InventoryLimits.CeilingZipReserveGigabytes;

    public int CeilingBulkScanParallel => InventoryLimits.CeilingBulkScanParallel;

    public int CeilingBulkRdpScanParallel => InventoryLimits.CeilingBulkRdpScanParallel;

    public static InventoryLimitsResponse From(InventoryLimits limits) =>
        new(limits.MaxServicesPerHost, limits.MaxCredentialsPerHost, limits.MaxTagsPerHost, limits.ScanUsersPreselectedUpTo, limits.ZipReserveGigabytes,
            limits.BulkScanParallel, limits.BulkRdpScanParallel, limits.ConnectionNetworks, limits.LocationTags, limits.UpdatedAtUtc);
}

public sealed record InventoryLimitsRequest : IValidatableObject
{
    [Range(1, InventoryLimits.CeilingServices, ErrorMessage = "Between 1 and 1000 services.")]
    public int MaxServicesPerHost { get; init; } = InventoryLimits.DefaultMaxServicesPerHost;

    [Range(1, InventoryLimits.CeilingCredentials, ErrorMessage = "Between 1 and 1000 credentials.")]
    public int MaxCredentialsPerHost { get; init; } = InventoryLimits.DefaultMaxCredentialsPerHost;

    [Range(1, InventoryLimits.CeilingTags, ErrorMessage = "Between 1 and 500 tags.")]
    public int MaxTagsPerHost { get; init; } = InventoryLimits.DefaultMaxTagsPerHost;

    /// <summary>0: found users always start unticked.</summary>
    [Range(0, InventoryLimits.CeilingScanUsers, ErrorMessage = "Between 0 and 1000 users.")]
    public int ScanUsersPreselectedUpTo { get; init; } = InventoryLimits.DefaultScanUsersPreselectedUpTo;

    /// <summary>0: a folder may use all the free space.</summary>
    [Range(0, InventoryLimits.CeilingZipReserveGigabytes, ErrorMessage = "Between 0 and 1000 GB.")]
    public int ZipReserveGigabytes { get; init; } = InventoryLimits.DefaultZipReserveGigabytes;

    [Range(1, InventoryLimits.CeilingBulkScanParallel, ErrorMessage = "Between 1 and 32 hosts.")]
    public int BulkScanParallel { get; init; } = InventoryLimits.DefaultBulkScanParallel;

    [Range(1, InventoryLimits.CeilingBulkRdpScanParallel, ErrorMessage = "Between 1 and 16 hosts.")]
    public int BulkRdpScanParallel { get; init; } = InventoryLimits.DefaultBulkRdpScanParallel;

    /// <summary>
    /// The networks whose connections scans record, in CIDR form, separated by commas, spaces or new
    /// lines (e.g. "10.0.0.0/8, 192.168.0.0/16"). Empty or null: every connection is recorded.
    /// </summary>
    [StringLength(InventoryLimits.ConnectionNetworksMaxLength, ErrorMessage = "Too long: list fewer networks.")]
    public string? ConnectionNetworks { get; init; }

    /// <summary>
    /// The tags that say where a host is, separated by commas (e.g. "datacenter, site"), when the same IP
    /// address can exist at different locations. Empty or null: addresses are unique.
    /// </summary>
    [StringLength(InventoryLimits.LocationTagsMaxLength, ErrorMessage = "Too long: list fewer tags.")]
    public string? LocationTags { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!NKeeper.Api.Inventory.Scanning.ConnectionNetworks.TryParse(ConnectionNetworks, out _, out var error))
        {
            yield return new ValidationResult(error, [nameof(ConnectionNetworks)]);
        }
    }
}
