using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace NKeeper.Infrastructure.Inventory;

/// <summary>
/// An outgoing connection a host was seen making: to which address, port and transport. Internal scans
/// record them (the host's open sockets, and new connections seen while the scan watched); connections
/// coming in to the host aren't kept here, since they're the other host's outgoing ones. One row per
/// destination, updated each time a scan sees it again, so the rows are what the host depends on.
/// </summary>
public sealed class HostConnection
{
    public const int AddressMaxLength = 45;

    /// <summary>The most connections kept for one host, so a busy host can't flood the table.</summary>
    public const int MaxPerHost = 2000;

    public Guid Id { get; set; }

    /// <summary>The host that opened the connection (the client).</summary>
    public Guid HostId { get; set; }

    /// <summary>The IP address it connected to.</summary>
    public string TargetAddress { get; set; } = string.Empty;

    /// <summary>The destination port: the service it uses.</summary>
    public int Port { get; set; }

    /// <summary>"tcp" or "udp".</summary>
    public string Transport { get; set; } = "tcp";

    public DateTimeOffset FirstSeenUtc { get; set; }

    public DateTimeOffset LastSeenUtc { get; set; }

    /// <summary>How many scans have seen it.</summary>
    public int TimesSeen { get; set; }
}

internal sealed class HostConnectionConfiguration : IEntityTypeConfiguration<HostConnection>
{
    public void Configure(EntityTypeBuilder<HostConnection> builder)
    {
        builder.ToTable("HostConnections", t => t.HasCheckConstraint("CK_HostConnections_Port", "\"Port\" BETWEEN 1 AND 65535"));
        builder.Property(c => c.TargetAddress).HasMaxLength(HostConnection.AddressMaxLength).IsRequired();
        builder.Property(c => c.Transport).HasMaxLength(3).IsRequired();
        builder.HasIndex(c => new { c.HostId, c.TargetAddress, c.Port, c.Transport }).IsUnique();
        builder.HasIndex(c => c.TargetAddress);
        builder.HasOne<Host>().WithMany().HasForeignKey(c => c.HostId).OnDelete(DeleteBehavior.Cascade);
    }
}
