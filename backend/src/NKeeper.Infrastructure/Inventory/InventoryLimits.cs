using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using NKeeper.Infrastructure.Identity;
using NKeeper.Infrastructure.Persistence;

namespace NKeeper.Infrastructure.Inventory;

/// <summary>
/// How much a host may hold, how scans pre-select what they find, and the disk space folder downloads leave free, set by administrators on the Settings page.
/// A single row (<see cref="SingletonId"/>); until it's first saved, the defaults apply.
/// </summary>
public sealed class InventoryLimits
{
    public const int SingletonId = 1;

    public const int DefaultMaxServicesPerHost = 100;
    public const int DefaultMaxCredentialsPerHost = 100;
    public const int DefaultMaxTagsPerHost = 50;
    public const int DefaultScanUsersPreselectedUpTo = 10;
    public const int DefaultZipReserveGigabytes = 5;
    public const int DefaultBulkScanParallel = 4;
    public const int DefaultBulkRdpScanParallel = 2;

    /// <summary>The most a setting may be raised to: past these, the host editor and its requests get unwieldy.</summary>
    public const int CeilingServices = 1000;
    public const int CeilingCredentials = 1000;
    public const int CeilingTags = 500;
    public const int CeilingScanUsers = 1000;
    public const int CeilingZipReserveGigabytes = 1000;
    public const int CeilingBulkScanParallel = 32;
    public const int CeilingBulkRdpScanParallel = 16;

    /// <summary>The longest <see cref="ConnectionNetworks"/> may be.</summary>
    public const int ConnectionNetworksMaxLength = 2000;

    /// <summary>The longest <see cref="LocationTags"/> may be.</summary>
    public const int LocationTagsMaxLength = 500;

    public int Id { get; set; } = SingletonId;

    public int MaxServicesPerHost { get; set; } = DefaultMaxServicesPerHost;

    public int MaxCredentialsPerHost { get; set; } = DefaultMaxCredentialsPerHost;

    public int MaxTagsPerHost { get; set; } = DefaultMaxTagsPerHost;

    /// <summary>
    /// A scan that finds this many new users or fewer offers them ticked; more, and they all start unticked
    /// (a server with many accounts rarely needs every one as a credential).
    /// </summary>
    public int ScanUsersPreselectedUpTo { get; set; } = DefaultScanUsersPreselectedUpTo;

    /// <summary>A folder is only zipped for download if the server would still have this much free beyond the folder's size.</summary>
    public int ZipReserveGigabytes { get; set; } = DefaultZipReserveGigabytes;

    /// <summary>Bulk internal scans: how many hosts are scanned over SSH or RPC at the same time.</summary>
    public int BulkScanParallel { get; set; } = DefaultBulkScanParallel;

    /// <summary>
    /// Bulk internal scans: how many hosts are scanned over Remote Desktop at the same time (on top of
    /// SSH and RPC ones). Each holds a whole desktop session in guacd for a minute or two.
    /// </summary>
    public int BulkRdpScanParallel { get; set; } = DefaultBulkRdpScanParallel;

    /// <summary>
    /// The networks whose connections internal scans record for the dependency map, in CIDR form and
    /// separated by ", " (e.g. "10.0.0.0/8, 192.168.0.0/16"): connections to addresses outside them,
    /// such as servers on the internet, aren't recorded. Null records every connection.
    /// </summary>
    public string? ConnectionNetworks { get; set; }

    /// <summary>
    /// The tags that say where a host is, separated by ", " (e.g. "datacenter, site"): the same IP address
    /// can exist at different locations. Null when addresses are taken to be unique.
    /// </summary>
    public string? LocationTags { get; set; }

    /// <summary>The names in <see cref="LocationTags"/>.</summary>
    public IReadOnlyList<string> LocationTagNames() => SplitTagNames(LocationTags);

    public static IReadOnlyList<string> SplitTagNames(string? names) =>
        [.. (names ?? "").Split([',', '\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase)];

    public DateTimeOffset? UpdatedAtUtc { get; set; }

    public Guid? UpdatedByUserId { get; set; }

    /// <summary>The saved limits, or the defaults when none were saved.</summary>
    public static async Task<InventoryLimits> ReadAsync(NKeeperDbContext db, CancellationToken cancellationToken) =>
        await db.InventoryLimits.AsNoTracking().FirstOrDefaultAsync(l => l.Id == SingletonId, cancellationToken) ?? new InventoryLimits();
}

internal sealed class InventoryLimitsConfiguration : IEntityTypeConfiguration<InventoryLimits>
{
    public void Configure(EntityTypeBuilder<InventoryLimits> builder)
    {
        builder.ToTable("InventoryLimits", t => t.HasCheckConstraint("CK_InventoryLimits_Singleton", $"\"Id\" = {InventoryLimits.SingletonId}"));
        builder.Property(l => l.Id).ValueGeneratedNever();
        builder.Property(l => l.ConnectionNetworks).HasMaxLength(InventoryLimits.ConnectionNetworksMaxLength);
        builder.Property(l => l.LocationTags).HasMaxLength(InventoryLimits.LocationTagsMaxLength);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(l => l.UpdatedByUserId).OnDelete(DeleteBehavior.SetNull);
    }
}
