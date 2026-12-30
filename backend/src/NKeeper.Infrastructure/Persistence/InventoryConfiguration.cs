using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NKeeper.Infrastructure.Access;
using NKeeper.Infrastructure.Identity;
using NKeeper.Infrastructure.Inventory;

namespace NKeeper.Infrastructure.Persistence;

internal sealed class HostConfiguration : IEntityTypeConfiguration<Host>
{
    public void Configure(EntityTypeBuilder<Host> builder)
    {
        builder.ToTable("Hosts");
        builder.Property(h => h.Name).HasMaxLength(200).IsRequired();
        builder.Property(h => h.Hostname).HasMaxLength(253);
        builder.Property(h => h.IpAddress).HasMaxLength(45);
        builder.Property(h => h.MacAddress).HasMaxLength(17);
        builder.Property(h => h.Description).HasMaxLength(4000);
        builder.Property(h => h.VirtualMachineId).HasMaxLength(128);
        builder.Property(h => h.SerialNumber).HasMaxLength(128);
        builder.Property(h => h.ZabbixHostId).HasMaxLength(Host.ZabbixHostIdMaxLength);
        builder.Property(h => h.Interfaces).HasConversion(HostInterfacesConversion.Converter, HostInterfacesConversion.Comparer)
            .HasColumnType("jsonb").HasDefaultValueSql("'[]'::jsonb").ValueGeneratedNever();
        builder.ToTable(t => t.HasCheckConstraint("CK_Hosts_Address", "\"Hostname\" IS NOT NULL OR \"IpAddress\" IS NOT NULL"));

        // A VM's hypervisor is another host; deleting the hypervisor keeps its VMs and clears the link.
        builder.HasOne<Host>().WithMany().HasForeignKey(h => h.HypervisorId).OnDelete(DeleteBehavior.SetNull);
        builder.HasIndex(h => h.VirtualMachineId);

        // A jump host is another host; deleting it (or its credential) clears the setting.
        builder.HasOne<Host>().WithMany().HasForeignKey(h => h.JumpHostId).OnDelete(DeleteBehavior.SetNull);
        builder.HasOne<HostCredential>().WithMany().HasForeignKey(h => h.JumpCredentialId).OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(h => h.Name);
        builder.HasIndex(h => h.Hostname);
        builder.HasIndex(h => h.IpAddress);

        builder.HasMany(h => h.Services).WithOne().HasForeignKey(s => s.HostId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(h => h.Tags).WithOne().HasForeignKey(t => t.HostId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(h => h.Credentials).WithOne().HasForeignKey(c => c.HostId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(h => h.TrustedKeys).WithOne().HasForeignKey(k => k.HostId).OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(h => h.CreatedByUserId).OnDelete(DeleteBehavior.SetNull);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(h => h.UpdatedByUserId).OnDelete(DeleteBehavior.SetNull);
    }
}

internal sealed class HostServiceConfiguration : IEntityTypeConfiguration<HostService>
{
    public void Configure(EntityTypeBuilder<HostService> builder)
    {
        builder.ToTable("HostServices", t => t.HasCheckConstraint("CK_HostServices_Port", "\"Port\" IS NULL OR (\"Port\" BETWEEN 1 AND 65535)"));
        builder.Property(s => s.Protocol).HasConversion(ProtocolConversion.Converter).HasMaxLength(32);
        builder.Property(s => s.Label).HasMaxLength(100);
        builder.Property(s => s.RdpSecurity).HasConversion<string>().HasMaxLength(16);
        builder.Property(s => s.Address).HasMaxLength(253);
        builder.Property(s => s.Instance).HasMaxLength(HostService.InstanceMaxLength);
        builder.HasIndex(s => new { s.HostId, s.Position });
        builder.HasIndex(s => s.Protocol);
    }
}

/// <summary>
/// Protocols are stored by name. A name this build doesn't know (written by a newer or a feature
/// build sharing the database) reads as <see cref="ServiceProtocol.Other"/> instead of failing every
/// query that loads services, which would take the whole host list down.
/// </summary>
internal static class ProtocolConversion
{
    public static readonly ValueConverter<ServiceProtocol, string> Converter = new(p => p.ToString(), s => Parse(s));

    private static ServiceProtocol Parse(string value) =>
        Enum.TryParse<ServiceProtocol>(value, ignoreCase: false, out var protocol) && Enum.IsDefined(protocol) ? protocol : ServiceProtocol.Other;
}

internal sealed class HostTagConfiguration : IEntityTypeConfiguration<HostTag>
{
    public void Configure(EntityTypeBuilder<HostTag> builder)
    {
        builder.ToTable("HostTags");
        builder.Property(t => t.Name).HasMaxLength(HostTag.NameMaxLength).IsRequired();
        builder.Property(t => t.Value).HasMaxLength(HostTag.ValueMaxLength).IsRequired();
        builder.HasIndex(t => new { t.HostId, t.Name, t.Value }).IsUnique();
        // Supports "every host with tag env" / "env: production" lookups across hosts.
        builder.HasIndex(t => new { t.Name, t.Value });
    }
}

internal sealed class HostTrustedKeyConfiguration : IEntityTypeConfiguration<HostTrustedKey>
{
    public void Configure(EntityTypeBuilder<HostTrustedKey> builder)
    {
        builder.ToTable("HostTrustedKeys");
        builder.Property(k => k.Protocol).HasConversion(ProtocolConversion.Converter).HasMaxLength(32);
        builder.Property(k => k.Algorithm).HasMaxLength(64).IsRequired();
        builder.Property(k => k.Fingerprint).HasMaxLength(128).IsRequired();
        builder.HasIndex(k => new { k.HostId, k.Protocol, k.Port, k.Algorithm }).IsUnique();
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(k => k.TrustedByUserId).OnDelete(DeleteBehavior.SetNull);
    }
}

internal sealed class HostCredentialConfiguration : IEntityTypeConfiguration<HostCredential>
{
    public void Configure(EntityTypeBuilder<HostCredential> builder)
    {
        builder.ToTable("HostCredentials");
        builder.Property(c => c.Label).HasMaxLength(100);
        builder.Property(c => c.Username).HasMaxLength(256);
        builder.Property(c => c.Domain).HasMaxLength(256);
        builder.Property(c => c.Notes).HasMaxLength(2000);
        builder.HasIndex(c => new { c.HostId, c.Position });
    }
}

internal sealed class HostAccessGrantConfiguration : IEntityTypeConfiguration<HostAccessGrant>
{
    public void Configure(EntityTypeBuilder<HostAccessGrant> builder)
    {
        builder.ToTable("HostAccessGrants", t => t.HasCheckConstraint(
            "CK_HostAccessGrants_Target",
            "(\"HostId\" IS NOT NULL AND \"TagName\" IS NULL AND \"TagValue\" IS NULL) OR (\"HostId\" IS NULL AND \"TagName\" IS NOT NULL)"));
        builder.Property(g => g.TagName).HasMaxLength(HostTag.NameMaxLength);
        builder.Property(g => g.TagValue).HasMaxLength(HostTag.ValueMaxLength);
        builder.Property(g => g.Level).HasConversion<string>().HasMaxLength(16);
        builder.HasIndex(g => g.UserId);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(g => g.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Host>().WithMany().HasForeignKey(g => g.HostId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(g => g.CreatedByUserId).OnDelete(DeleteBehavior.SetNull);
    }
}
