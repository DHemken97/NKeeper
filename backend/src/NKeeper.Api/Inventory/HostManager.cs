using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using NKeeper.Api.Access;
using NKeeper.Api.Contracts.Inventory;
using NKeeper.Api.Contracts.Zabbix;
using NKeeper.Api.Zabbix;
using NKeeper.Infrastructure.Inventory;
using NKeeper.Infrastructure.Persistence;
using Host = NKeeper.Infrastructure.Inventory.Host;

namespace NKeeper.Api.Inventory;

/// <summary>
/// Manages hosts together with the tags, services and credentials they own.
/// Credential secrets go in encrypted and never come back out.
/// </summary>
public sealed class HostManager(NKeeperDbContext db, HostAccess access, CredentialProtector protector, TimeProvider timeProvider)
{
    private static readonly Expression<Func<Host, HostResponse>> Projection = h => new HostResponse(
        h.Id,
        h.Name,
        h.Hostname,
        h.IpAddress,
        h.MacAddress,
        h.Description,
        h.IsVirtualMachine,
        h.HypervisorId,
        h.VirtualMachineId,
        h.HypervisorSeenAtUtc,
        h.CpuCores,
        h.MemoryMiB,
        h.SerialNumber,
        h.JumpHostId,
        h.JumpCredentialId,
        h.ZabbixHostId,
        h.Tags
            .OrderBy(t => t.Name.ToUpper()).ThenBy(t => t.Value.ToUpper())
            .Select(t => new HostTagResponse(t.Name, t.Value == "" ? null : t.Value, t.Inheritable))
            .ToList(),
        h.Services
            .OrderBy(s => s.Position)
            .Select(s => new HostServiceResponse(
                s.Protocol, s.Port, s.Label, s.Protocol == ServiceProtocol.Rdp ? s.RdpSecurity ?? RdpSecurityMode.Auto : null, s.Address, s.Instance, s.Id, s.Tools))
            .ToList(),
        h.Credentials
            .OrderBy(c => c.Position)
            .Select(c => new HostCredentialResponse(c.Id, c.Label, c.Username, c.Domain, c.Notes, c.ProtectedPassword != null, c.ProtectedPrivateKey != null, c.ServiceIds, c.ProtectedSudoPassword != null))
            .ToList(),
        h.TrustedKeys
            .OrderBy(k => k.Protocol).ThenBy(k => k.Port).ThenBy(k => k.Algorithm)
            .Select(k => new TrustedKeyResponse(k.Protocol, k.Port, k.Algorithm, k.Fingerprint, k.TrustedAtUtc))
            .ToList(),
        h.CreatedAtUtc,
        h.UpdatedAtUtc,
        h.Version,
        false,
        HostInterfaces.ToResponse(h.Interfaces));

    /// <summary>
    /// Every host the user can see, ordered by name. The client searches, groups and sorts it
    /// locally, which keeps the connection tree instant (hundreds to a few thousand hosts).
    /// </summary>
    public async Task<List<HostResponse>> ListAsync(RequestUser user, CancellationToken cancellationToken)
    {
        var hosts = await access.Visible(user).AsNoTracking()
            .OrderBy(h => h.Name.ToUpper()).ThenBy(h => h.Id)
            .Select(Projection)
            .AsSplitQuery()
            .ToListAsync(cancellationToken);
        var manageable = await access.ManageableAsync(user, cancellationToken);
        return [.. hosts.Select(h => h with { CanManage = manageable?.Contains(h.Id) ?? true })];
    }

    /// <returns>The host, or null when it doesn't exist or the user can't see it.</returns>
    public async Task<HostResponse?> GetAsync(Guid id, RequestUser user, CancellationToken cancellationToken)
    {
        var host = await access.Visible(user).AsNoTracking().Where(h => h.Id == id).Select(Projection).AsSplitQuery().FirstOrDefaultAsync(cancellationToken);
        return host is null
            ? null
            : host with { CanManage = await access.GetPermissionAsync(id, user, cancellationToken) == HostPermission.Manage };
    }

    /// <summary>Creates a host. Only administrators may (enforced by the controller).</summary>
    public async Task<HostResponse> CreateAsync(HostRequest request, RequestUser user, CancellationToken cancellationToken)
    {
        var userId = user.Id;
        var host = new Host { Id = Guid.NewGuid(), CreatedAtUtc = timeProvider.GetUtcNow(), CreatedByUserId = userId };
        await CheckLimitsAsync(request, (0, 0, 0), cancellationToken);
        await CheckHypervisorAsync(host.Id, request.IsVirtualMachine ? request.HypervisorId : null, user, cancellationToken);
        await CheckJumpHostAsync(host.Id, request, user, cancellationToken);
        Apply(host, request, userId, await LoadCopySourcesAsync(request, user, cancellationToken));
        await AddSaCredentialsAsync(host, [], cancellationToken);
        db.Hosts.Add(host);
        await db.SaveChangesAsync(cancellationToken);
        return (await GetAsync(host.Id, user, cancellationToken))!;
    }

    /// <returns>The updated host, or null when it does not exist or isn't visible to the user.</returns>
    /// <exception cref="DbUpdateConcurrencyException">The host changed since <see cref="HostRequest.Version"/>.</exception>
    /// <exception cref="HostAccessDeniedException">The user can see the host but not manage it.</exception>
    public async Task<HostResponse?> UpdateAsync(Guid id, HostRequest request, RequestUser user, CancellationToken cancellationToken)
    {
        if (!await RequireManageAsync(id, user, cancellationToken))
        {
            return null;
        }

        var userId = user.Id;
        if (request.Version is not { } version)
        {
            throw new InventoryValidationException("version", "The version of the host being edited is required.");
        }

        var host = await db.Hosts
            .Include(h => h.Services)
            .Include(h => h.Tags)
            .Include(h => h.Credentials)
            .AsSplitQuery()
            .FirstOrDefaultAsync(h => h.Id == id, cancellationToken);
        if (host is null)
        {
            return null;
        }

        db.Entry(host).Property(h => h.Version).OriginalValue = version;
        await CheckLimitsAsync(request, (host.Tags.Count, host.Services.Count, host.Credentials.Count), cancellationToken);
        await CheckHypervisorAsync(id, request.IsVirtualMachine ? request.HypervisorId : null, user, cancellationToken);
        await CheckJumpHostAsync(id, request, user, cancellationToken);
        var previousAddress = (host.Hostname, host.IpAddress);
        var previousIdracAddresses = IdracAddresses(host);
        var previousSqlServers = SqlServerKeys(host);
        Apply(host, request, userId, await LoadCopySourcesAsync(request, user, cancellationToken));
        await AddSaCredentialsAsync(host, previousSqlServers, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        // A new address may be a different machine: its keys and certificates must be confirmed again.
        if ((host.Hostname, host.IpAddress) != previousAddress)
        {
            await db.HostTrustedKeys.Where(k => k.HostId == id).ExecuteDeleteAsync(cancellationToken);
        }
        else if (!IdracAddresses(host).SetEquals(previousIdracAddresses))
        {
            // The iDRAC has its own address, and identities trusted for it are kept under its protocol.
            await db.HostTrustedKeys.Where(k => k.HostId == id && k.Protocol == ServiceProtocol.Idrac).ExecuteDeleteAsync(cancellationToken);
        }

        // Editing tags can move a host out of the user's own grants; then it is simply no longer visible.
        return await GetAsync(id, user, cancellationToken);
    }

    /// <summary>
    /// Records where virtual machines run, as found by scanning their hypervisors: each guest becomes
    /// a VM on that host, with its platform identity and the time it was seen there.
    /// </summary>
    /// <returns>The updated hosts.</returns>
    /// <exception cref="HostAccessDeniedException">A guest is missing or the user can't manage it.</exception>
    public async Task<List<HostResponse>> LinkVirtualMachinesAsync(IReadOnlyList<HypervisorLinkRequest> links, RequestUser user, CancellationToken cancellationToken)
    {
        var ids = links.Select(l => l.GuestId).Distinct().ToList();
        var guests = await access.Manageable(user).Where(h => ids.Contains(h.Id)).ToDictionaryAsync(h => h.Id, cancellationToken);
        if (guests.Count != ids.Count)
        {
            throw new HostAccessDeniedException();
        }

        var now = timeProvider.GetUtcNow();
        for (var index = 0; index < links.Count; index++)
        {
            var link = links[index];
            await CheckHypervisorAsync(link.GuestId, link.HypervisorId, user, cancellationToken, $"links[{index}].hypervisorId");
            var guest = guests[link.GuestId];
            guest.IsVirtualMachine = true;
            guest.HypervisorId = link.HypervisorId;
            guest.VirtualMachineId = InventoryText.TrimToNull(link.VirtualMachineId) ?? guest.VirtualMachineId;
            guest.CpuCores = link.CpuCores ?? guest.CpuCores;
            guest.MemoryMiB = link.MemoryMiB ?? guest.MemoryMiB;
            if (link.Interfaces is not null)
            {
                guest.Interfaces = HostInterfaces.WithHypervisors(guest.Interfaces, HostInterfaces.FromRequest(link.Interfaces));
            }

            guest.HypervisorSeenAtUtc = now;
            guest.UpdatedAtUtc = now;
            guest.UpdatedByUserId = user.Id;
        }

        await db.SaveChangesAsync(cancellationToken);
        var updated = new List<HostResponse>(ids.Count);
        foreach (var id in ids)
        {
            if (await GetAsync(id, user, cancellationToken) is { } host)
            {
                updated.Add(host);
            }
        }

        return updated;
    }

    /// <summary>
    /// Adds hosts for VMs and containers found by scanning their hypervisor, each already linked to
    /// it (with its VM identity and when it was seen). Administrators only (enforced by the controller).
    /// </summary>
    /// <returns>The new hosts.</returns>
    public async Task<List<HostResponse>> CreateFromScanAsync(IReadOnlyList<ScannedHostRequest> requests, RequestUser user, CancellationToken cancellationToken)
    {
        var hypervisors = requests.Select(r => r.HypervisorId).Distinct().ToList();
        var visible = await access.Visible(user).Where(h => hypervisors.Contains(h.Id)).Select(h => h.Id).ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var hosts = new List<Host>(requests.Count);
        for (var index = 0; index < requests.Count; index++)
        {
            var request = requests[index];
            var field = $"hosts[{index}]";
            var hostname = InventoryText.TrimToNull(request.Hostname);
            string? ip = null, mac = null;
            if (hostname is not null && !NetworkAddress.IsValidHostname(hostname))
            {
                throw new InventoryValidationException($"{field}.hostname", $"“{hostname}” isn't a valid hostname.");
            }

            if (InventoryText.TrimToNull(request.IpAddress) is { } rawIp && !NetworkAddress.TryNormalizeIp(rawIp, out ip))
            {
                throw new InventoryValidationException($"{field}.ipAddress", $"“{rawIp}” isn't a valid IP address.");
            }

            if (hostname is null && ip is null)
            {
                throw new InventoryValidationException($"{field}.hostname", $"“{request.Name}” needs a hostname or an IP address.");
            }

            if (InventoryText.TrimToNull(request.MacAddress) is { } rawMac && !NetworkAddress.TryNormalizeMac(rawMac, out mac))
            {
                mac = null; // A MAC address is a nice-to-have: leave it out rather than refuse the host.
            }

            if (!visible.Contains(request.HypervisorId))
            {
                throw new InventoryValidationException($"{field}.hypervisorId", "The host it runs on no longer exists.");
            }

            hosts.Add(new Host
            {
                Id = Guid.NewGuid(),
                Name = request.Name.Trim(),
                Hostname = hostname,
                IpAddress = ip,
                MacAddress = mac,
                Description = InventoryText.TrimToNull(request.Description),
                IsVirtualMachine = true,
                HypervisorId = request.HypervisorId,
                VirtualMachineId = InventoryText.TrimToNull(request.VirtualMachineId),
                CpuCores = request.CpuCores,
                MemoryMiB = request.MemoryMiB,
                Interfaces = HostInterfaces.FromRequest(request.Interfaces ?? []),
                HypervisorSeenAtUtc = now,
                CreatedAtUtc = now,
                CreatedByUserId = user.Id,
                UpdatedAtUtc = now,
                UpdatedByUserId = user.Id,
            });
        }

        db.Hosts.AddRange(hosts);
        await db.SaveChangesAsync(cancellationToken);
        var ids = hosts.Select(h => h.Id).ToList();
        var created = await access.Visible(user).AsNoTracking().Where(h => ids.Contains(h.Id))
            .OrderBy(h => h.Name.ToUpper()).ThenBy(h => h.Id)
            .Select(Projection).AsSplitQuery().ToListAsync(cancellationToken);
        return [.. created.Select(h => h with { CanManage = true })];
    }

    /// <summary>Links hosts to Zabbix hosts (or, with no Zabbix host ID, unlinks them).</summary>
    /// <returns>The updated hosts.</returns>
    /// <exception cref="HostAccessDeniedException">A host is missing or the user can't manage it.</exception>
    public async Task<List<HostResponse>> LinkZabbixAsync(IReadOnlyList<ZabbixLinkRequest> links, RequestUser user, CancellationToken cancellationToken)
    {
        var ids = links.Select(l => l.HostId).Distinct().ToList();
        var hosts = await access.Manageable(user).Where(h => ids.Contains(h.Id)).ToDictionaryAsync(h => h.Id, cancellationToken);
        if (hosts.Count != ids.Count)
        {
            throw new HostAccessDeniedException();
        }

        var now = timeProvider.GetUtcNow();
        foreach (var link in links)
        {
            var host = hosts[link.HostId];
            var zabbixHostId = InventoryText.TrimToNull(link.ZabbixHostId);
            if (host.ZabbixHostId != zabbixHostId)
            {
                host.ZabbixHostId = zabbixHostId;
                host.UpdatedAtUtc = now;
                host.UpdatedByUserId = user.Id;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        var manageable = await access.ManageableAsync(user, cancellationToken);
        var updated = await access.Visible(user).AsNoTracking().Where(h => ids.Contains(h.Id))
            .OrderBy(h => h.Name.ToUpper()).ThenBy(h => h.Id)
            .Select(Projection).AsSplitQuery().ToListAsync(cancellationToken);
        return [.. updated.Select(h => h with { CanManage = manageable?.Contains(h.Id) ?? true })];
    }

    /// <summary>
    /// Adds hosts for Zabbix hosts, from what Zabbix knows: the visible name, the main interface's IP
    /// address and DNS name, the inventory's MAC address and serial number, the description and tags
    /// (and, if asked, the host groups as <c>group</c> tags), each linked to its Zabbix host. Zabbix
    /// hosts already linked to an NKeeper host, or without an address, are skipped. Administrators
    /// only (enforced by the controller).
    /// </summary>
    internal async Task<ZabbixImportResponse> CreateFromZabbixAsync(
        IReadOnlyList<ZabbixHostRecord> records, bool groupsAsTags, RequestUser user, CancellationToken cancellationToken)
    {
        var ids = records.Select(r => r.Summary.HostId).ToList();
        var existing = await db.Hosts.AsNoTracking()
            .Where(h => h.ZabbixHostId != null && ids.Contains(h.ZabbixHostId))
            .Select(h => new { h.ZabbixHostId, h.Name })
            .ToListAsync(cancellationToken);
        var linkedTo = existing.GroupBy(h => h.ZabbixHostId!).ToDictionary(g => g.Key, g => g.First().Name);

        var now = timeProvider.GetUtcNow();
        var hosts = new List<Host>();
        var skipped = new List<ZabbixImportSkipped>();
        foreach (var record in records)
        {
            var zabbix = record.Summary;
            if (linkedTo.TryGetValue(zabbix.HostId, out var nkeeperName))
            {
                skipped.Add(new ZabbixImportSkipped(zabbix.HostId, zabbix.Name, $"Already in NKeeper as “{nkeeperName}”."));
                continue;
            }

            var ip = zabbix.IpAddresses.Count > 0 ? zabbix.IpAddresses[0] : null;
            var hostname = zabbix.DnsNames.FirstOrDefault(NetworkAddress.IsValidHostname)
                // The technical name is often the machine's hostname.
                ?? (NetworkAddress.IsValidHostname(zabbix.Host) && ip is null ? zabbix.Host : null);
            if (hostname is null && ip is null)
            {
                skipped.Add(new ZabbixImportSkipped(zabbix.HostId, zabbix.Name, "Zabbix has no IP address or DNS name for it."));
                continue;
            }

            var host = new Host
            {
                Id = Guid.NewGuid(),
                Name = Truncate(zabbix.Name, 200),
                Hostname = hostname,
                IpAddress = ip,
                MacAddress = zabbix.MacAddresses.Count > 0 ? zabbix.MacAddresses[0] : null,
                Description = record.Description is null ? null : Truncate(record.Description, 4000),
                SerialNumber = record.SerialNumber is null ? null : Truncate(record.SerialNumber, 128),
                ZabbixHostId = zabbix.HostId,
                CreatedAtUtc = now,
                CreatedByUserId = user.Id,
                UpdatedAtUtc = now,
                UpdatedByUserId = user.Id,
            };
            var tags = zabbix.Tags.Select(t => (Name: t.Name, Value: t.Value))
                .Concat(groupsAsTags ? record.Groups.Select(g => (Name: "group", Value: (string?)g)) : []);
            ApplyTags(host, tags
                // "name:value" is NKeeper's search syntax, so tag names can't have a colon.
                .Where(t => t.Name.Trim().Length is > 0 and <= HostTag.NameMaxLength && !t.Name.Contains(':', StringComparison.Ordinal))
                .Where(t => (t.Value?.Length ?? 0) <= HostTag.ValueMaxLength)
                .Take(50)
                .Select(t => new HostTagRequest { Name = t.Name.Trim(), Value = t.Value }));
            hosts.Add(host);
        }

        db.Hosts.AddRange(hosts);
        await db.SaveChangesAsync(cancellationToken);
        var createdIds = hosts.Select(h => h.Id).ToList();
        var created = await access.Visible(user).AsNoTracking().Where(h => createdIds.Contains(h.Id))
            .OrderBy(h => h.Name.ToUpper()).ThenBy(h => h.Id)
            .Select(Projection).AsSplitQuery().ToListAsync(cancellationToken);
        return new ZabbixImportResponse([.. created.Select(h => h with { CanManage = true })], skipped);
    }

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length];

    /// <summary>
    /// Applies the same tag, hypervisor and service changes to many hosts in one transaction.
    /// Hosts the changes don't affect are left untouched (their update time doesn't move).
    /// </summary>
    /// <returns>Every selected host, as it is now.</returns>
    /// <exception cref="HostAccessDeniedException">A host is missing or the user can't manage it.</exception>
    public async Task<List<HostResponse>> BulkUpdateAsync(BulkHostUpdateRequest request, RequestUser user, CancellationToken cancellationToken)
    {
        var ids = request.HostIds.Distinct().ToHashSet();
        var hosts = await access.Manageable(user).Where(h => ids.Contains(h.Id))
            .Include(h => h.Tags).Include(h => h.Services).Include(h => h.Credentials).AsSplitQuery().ToListAsync(cancellationToken);
        if (hosts.Count != ids.Count)
        {
            throw new HostAccessDeniedException();
        }

        if (request.Hypervisor is { HypervisorId: { } hypervisorId })
        {
            await CheckBulkHypervisorAsync(hypervisorId, ids, user, cancellationToken);
        }

        var limits = await InventoryLimits.ReadAsync(db, cancellationToken);

        static string Norm(string? value) => value?.Trim() ?? string.Empty;
        var removals = request.RemoveTags.Select(r => (Name: Norm(r.Name), Value: r.Value is null ? null : Norm(r.Value))).ToList();
        var sets = request.SetTags.Select(t => (Name: Norm(t.Name), Value: Norm(t.Value), t.Inheritable)).ToList();
        var additions = request.AddTags.Select(t => (Name: Norm(t.Name), Value: Norm(t.Value), t.Inheritable)).ToList();
        var now = timeProvider.GetUtcNow();
        var idracChanged = new List<Guid>();
        var lostSsh = new List<Guid>();

        foreach (var host in hosts)
        {
            var changed = false;
            var previousIdracAddresses = IdracAddresses(host);
            // A host already over a lowered limit may stay there, but not gain more.
            var tagLimit = Math.Max(limits.MaxTagsPerHost, host.Tags.Count);
            var serviceLimit = Math.Max(limits.MaxServicesPerHost, host.Services.Count);
            var credentialLimit = Math.Max(limits.MaxCredentialsPerHost, host.Credentials.Count);
            bool Is(HostTag tag, string name, string? value) =>
                tag.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && (value is null || tag.Value.Equals(value, StringComparison.OrdinalIgnoreCase));

            foreach (var (name, value) in removals)
            {
                changed |= host.Tags.RemoveAll(t => Is(t, name, value)) > 0;
            }

            foreach (var (name, value, inheritable) in sets)
            {
                if (host.Tags.Count(t => Is(t, name, null)) == 1 && host.Tags.Any(t => Is(t, name, value) && t.Inheritable == inheritable))
                {
                    continue; // Already exactly this.
                }

                host.Tags.RemoveAll(t => Is(t, name, null));
                host.Tags.Add(new HostTag { Name = name, Value = value, Inheritable = inheritable });
                changed = true;
            }

            foreach (var (name, value, inheritable) in additions)
            {
                if (!host.Tags.Any(t => Is(t, name, value)))
                {
                    host.Tags.Add(new HostTag { Name = name, Value = value, Inheritable = inheritable });
                    changed = true;
                }
            }

            if (host.Tags.Count > tagLimit)
            {
                throw new InventoryValidationException("addTags", $"“{host.Name}” would have more than {limits.MaxTagsPerHost} tags (the limit set in Settings).");
            }

            if (request.Hypervisor is { } hypervisor)
            {
                var target = hypervisor.HypervisorId;
                if (host.HypervisorId != target || (target is not null && !host.IsVirtualMachine))
                {
                    host.IsVirtualMachine |= target is not null;
                    host.HypervisorId = target;
                    host.HypervisorSeenAtUtc = null;
                    changed = true;
                }
            }

            var hadSsh = host.Services.Any(s => s.Protocol == ServiceProtocol.Ssh);
            var previousSqlServers = SqlServerKeys(host);
            foreach (var removal in request.RemoveServices)
            {
                changed |= host.Services.RemoveAll(s => s.Protocol == removal.Protocol && (removal.Port is null || s.Port == removal.Port)) > 0;
            }

            foreach (var service in request.AddServices)
            {
                if (host.Services.Any(s => s.Protocol == service.Protocol && s.Port == service.Port))
                {
                    continue; // Already has it; its label and settings are kept.
                }

                var added = new HostService
                {
                    // Set now, so an "sa" credential can name it (see AddSaCredentials).
                    Id = Guid.NewGuid(),
                    Protocol = service.Protocol!.Value,
                    Port = service.Port,
                    Label = InventoryText.TrimToNull(service.Label),
                    Position = host.Services.Count == 0 ? 0 : host.Services.Max(s => s.Position) + 1,
                    RdpSecurity = service.Protocol == ServiceProtocol.Rdp && service.RdpSecurity is not RdpSecurityMode.Auto ? service.RdpSecurity : null,
                    Tools = ServiceTools.Normalize(service.Protocol!.Value, service.Tools),
                };
                host.Services.Add(added);
                db.Entry(added).State = EntityState.Added;
                changed = true;
            }

            if (host.Services.Count > serviceLimit)
            {
                throw new InventoryValidationException("addServices", $"“{host.Name}” would have more than {limits.MaxServicesPerHost} services (the limit set in Settings).");
            }

            changed |= ApplyBulkCredentials(host, request, credentialLimit, limits.MaxCredentialsPerHost);
            changed |= AddSaCredentials(host, previousSqlServers, credentialLimit);

            if (hadSsh && !host.Services.Any(s => s.Protocol == ServiceProtocol.Ssh))
            {
                lostSsh.Add(host.Id);
            }

            if (!IdracAddresses(host).SetEquals(previousIdracAddresses))
            {
                idracChanged.Add(host.Id);
            }

            if (changed)
            {
                host.UpdatedAtUtc = now;
                host.UpdatedByUserId = user.Id;
            }
        }

        // Hosts others are reached through must keep an SSH service.
        if (lostSsh.Count > 0)
        {
            var jumpHostId = await db.Hosts.AsNoTracking().Where(h => h.JumpHostId != null && lostSsh.Contains(h.JumpHostId.Value))
                .Select(h => h.JumpHostId).FirstOrDefaultAsync(cancellationToken);
            if (jumpHostId is { } id)
            {
                var name = hosts.First(h => h.Id == id).Name;
                throw new InventoryValidationException("removeServices", $"Other hosts are reached through “{name}”, so it needs its SSH service.");
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        if (idracChanged.Count > 0)
        {
            // Certificates trusted for an iDRAC belong to its address.
            await db.HostTrustedKeys.Where(k => idracChanged.Contains(k.HostId) && k.Protocol == ServiceProtocol.Idrac).ExecuteDeleteAsync(cancellationToken);
        }

        var updated = await access.Visible(user).AsNoTracking().Where(h => ids.Contains(h.Id))
            .OrderBy(h => h.Name.ToUpper()).ThenBy(h => h.Id)
            .Select(Projection).AsSplitQuery().ToListAsync(cancellationToken);
        return [.. updated.Select(h => h with { CanManage = true })];
    }

    /// <summary>
    /// Removes, then updates the secrets of, the matching credentials, then takes services off them, then adds
    /// new ones after the host's own (skipping accounts, or labels, it already has).
    /// </summary>
    /// <returns>Whether anything changed.</returns>
    private bool ApplyBulkCredentials(Host host, BulkHostUpdateRequest request, int credentialLimit, int configuredLimit)
    {
        static bool Same(string? a, string? b) => string.Equals(a?.Trim() ?? string.Empty, b?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        static bool Matches(HostCredential credential, BulkCredentialMatch match) =>
            (string.IsNullOrWhiteSpace(match.Username) || Same(credential.Username, match.Username))
            && (string.IsNullOrWhiteSpace(match.Domain) || Same(credential.Domain, match.Domain))
            && (string.IsNullOrWhiteSpace(match.Label) || Same(credential.Label, match.Label));

        var changed = false;
        foreach (var removal in request.RemoveCredentials)
        {
            // Hosts reached through this one fall back to its first usable credential (the reference is cleared).
            changed |= host.Credentials.RemoveAll(c => Matches(c, removal)) > 0;
        }

        foreach (var update in request.UpdateCredentials)
        {
            foreach (var credential in host.Credentials.Where(c => Matches(c, update)))
            {
                // Secrets are stored exactly as entered (no trimming): whitespace can be significant.
                if (!string.IsNullOrEmpty(update.Password))
                {
                    credential.ProtectedPassword = protector.Protect(update.Password);
                }
                else if (update.ClearPassword)
                {
                    credential.ProtectedPassword = null;
                }

                if (!string.IsNullOrEmpty(update.PrivateKey))
                {
                    credential.ProtectedPrivateKey = protector.Protect(update.PrivateKey);
                }
                else if (update.ClearPrivateKey)
                {
                    credential.ProtectedPrivateKey = null;
                }

                if (!string.IsNullOrEmpty(update.SudoPassword))
                {
                    credential.ProtectedSudoPassword = protector.Protect(update.SudoPassword);
                }
                else if (update.ClearSudoPassword)
                {
                    credential.ProtectedSudoPassword = null;
                }

                changed = true;
            }
        }

        foreach (var removal in request.RemoveCredentialServices)
        {
            var dropped = host.Services.Where(s => removal.Protocols.Contains(s.Protocol)).Select(s => s.Id).ToHashSet();
            if (dropped.Count == 0)
            {
                continue;
            }

            foreach (var credential in host.Credentials.Where(c => Matches(c, removal)))
            {
                // Used with all services: from now on, with all the others.
                var current = credential.ServiceIds ?? [.. host.Services.OrderBy(s => s.Position).Select(s => s.Id)];
                if (current.Any(dropped.Contains))
                {
                    credential.ServiceIds = [.. current.Where(id => !dropped.Contains(id))];
                    changed = true;
                }
            }
        }

        foreach (var addition in request.AddCredentials)
        {
            var exists = string.IsNullOrWhiteSpace(addition.Username)
                ? host.Credentials.Any(c => string.IsNullOrWhiteSpace(c.Username) && Same(c.Label, addition.Label))
                : host.Credentials.Any(c => Same(c.Username, addition.Username) && Same(c.Domain, addition.Domain));
            if (exists)
            {
                continue;
            }

            host.Credentials.Add(new HostCredential
            {
                Label = InventoryText.TrimToNull(addition.Label),
                Username = InventoryText.TrimToNull(addition.Username),
                Domain = InventoryText.TrimToNull(addition.Domain),
                Notes = InventoryText.TrimToNull(addition.Notes),
                Position = host.Credentials.Count == 0 ? 0 : host.Credentials.Max(c => c.Position) + 1,
                ProtectedPassword = string.IsNullOrEmpty(addition.Password) ? null : protector.Protect(addition.Password),
                ProtectedPrivateKey = string.IsNullOrEmpty(addition.PrivateKey) ? null : protector.Protect(addition.PrivateKey),
                ProtectedSudoPassword = string.IsNullOrEmpty(addition.SudoPassword) ? null : protector.Protect(addition.SudoPassword),
            });
            changed = true;
        }

        if (host.Credentials.Count > credentialLimit)
        {
            throw new InventoryValidationException("addCredentials", $"“{host.Name}” would have more than {configuredLimit} credentials (the limit set in Settings).");
        }

        return changed;
    }

    /// <summary>The hypervisor must be visible, not one of the hosts, and not run (eventually) on one of them.</summary>
    private async Task CheckBulkHypervisorAsync(Guid hypervisorId, HashSet<Guid> hostIds, RequestUser user, CancellationToken cancellationToken)
    {
        if (hostIds.Contains(hypervisorId))
        {
            throw new InventoryValidationException("hypervisor", "The host they run on can't be one of the selected hosts.");
        }

        if (!await access.Visible(user).AnyAsync(h => h.Id == hypervisorId, cancellationToken))
        {
            throw new InventoryValidationException("hypervisor", "That host no longer exists. Choose another.");
        }

        var links = await db.Hosts.AsNoTracking()
            .Where(h => h.HypervisorId != null)
            .Select(h => new { h.Id, h.HypervisorId })
            .ToDictionaryAsync(h => h.Id, h => h.HypervisorId!.Value, cancellationToken);
        var seen = new HashSet<Guid>();
        for (Guid? current = hypervisorId; current is { } next && seen.Add(next); current = links.TryGetValue(next, out var parent) ? parent : null)
        {
            if (hostIds.Contains(next))
            {
                throw new InventoryValidationException("hypervisor", "That host runs on one of the selected hosts, so they can't run on it.");
            }
        }
    }

    /// <summary>Forgets every trusted SSH host key and RDP certificate, so the next connection asks again.</summary>
    /// <returns>False when the host does not exist or isn't visible to the user.</returns>
    /// <summary>
    /// A host's tags, services and credentials within the limits an administrator set (Settings ▸ Limits). A host
    /// already over a lowered limit can still be saved, as long as it doesn't gain more.
    /// </summary>
    private async Task CheckLimitsAsync(HostRequest request, (int Tags, int Services, int Credentials) now, CancellationToken cancellationToken)
    {
        var limits = await InventoryLimits.ReadAsync(db, cancellationToken);
        if (request.Tags.Length > Math.Max(limits.MaxTagsPerHost, now.Tags))
        {
            throw new InventoryValidationException("tags", $"A host can have at most {limits.MaxTagsPerHost} tags (the limit set in Settings).");
        }

        if (request.Services.Length > Math.Max(limits.MaxServicesPerHost, now.Services))
        {
            throw new InventoryValidationException("services", $"A host can have at most {limits.MaxServicesPerHost} services (the limit set in Settings).");
        }

        if (request.Credentials.Length > Math.Max(limits.MaxCredentialsPerHost, now.Credentials))
        {
            throw new InventoryValidationException("credentials", $"A host can have at most {limits.MaxCredentialsPerHost} credentials (the limit set in Settings).");
        }
    }

    public async Task<bool> ForgetTrustedKeysAsync(Guid id, RequestUser user, CancellationToken cancellationToken)
    {
        if (!await RequireManageAsync(id, user, cancellationToken))
        {
            return false;
        }

        await db.HostTrustedKeys.Where(k => k.HostId == id).ExecuteDeleteAsync(cancellationToken);
        return true;
    }

    /// <summary>Deletes the host; its tags, services, credentials and access grants go with it (cascade).</summary>
    /// <returns>False when the host does not exist or isn't visible to the user.</returns>
    public async Task<bool> DeleteAsync(Guid id, RequestUser user, CancellationToken cancellationToken) =>
        await RequireManageAsync(id, user, cancellationToken)
        && await db.Hosts.Where(h => h.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;

    /// <returns>False when the host is not visible; throws when it is visible but not manageable.</returns>
    private async Task<bool> RequireManageAsync(Guid id, RequestUser user, CancellationToken cancellationToken) =>
        await access.GetPermissionAsync(id, user, cancellationToken) switch
        {
            HostPermission.None => false,
            HostPermission.Manage => true,
            _ => throw new HostAccessDeniedException(),
        };

    /// <summary>
    /// A VM's hypervisor must be another host the user can see, and following "runs on" from it
    /// must not lead back to this host (nested virtualisation is fine; a loop isn't).
    /// </summary>
    private async Task CheckHypervisorAsync(Guid hostId, Guid? requested, RequestUser user, CancellationToken cancellationToken, string field = "hypervisorId")
    {
        if (requested is not { } hypervisorId)
        {
            return;
        }

        if (hypervisorId == hostId)
        {
            throw new InventoryValidationException(field, "A virtual machine can't run on itself.");
        }

        if (!await access.Visible(user).AnyAsync(h => h.Id == hypervisorId, cancellationToken))
        {
            throw new InventoryValidationException(field, "The host it runs on no longer exists. Choose another.");
        }

        var links = await db.Hosts.AsNoTracking()
            .Where(h => h.HypervisorId != null)
            .Select(h => new { h.Id, h.HypervisorId })
            .ToDictionaryAsync(h => h.Id, h => h.HypervisorId!.Value, cancellationToken);
        var seen = new HashSet<Guid>();
        for (Guid? current = hypervisorId; current is { } next && seen.Add(next); current = links.TryGetValue(next, out var parent) ? parent : null)
        {
            if (next == hostId)
            {
                throw new InventoryValidationException(field, "That host runs on this one, so this one can't run on it.");
            }
        }
    }

    /// <summary>
    /// A jump host must be another host the user can see, with an SSH service, and not reached
    /// through a jump host itself (one hop); hosts that are jump hosts can't get one. Its credential,
    /// when given, must be one of its own.
    /// </summary>
    private async Task CheckJumpHostAsync(Guid hostId, HostRequest request, RequestUser user, CancellationToken cancellationToken)
    {
        if (request.JumpHostId is not { } jumpId)
        {
            return;
        }

        if (jumpId == hostId)
        {
            throw new InventoryValidationException("jumpHostId", "A host can't be reached through itself.");
        }

        var jump = await access.Visible(user).AsNoTracking()
            .Where(h => h.Id == jumpId)
            .Select(h => new { h.JumpHostId, HasSsh = h.Services.Any(s => s.Protocol == ServiceProtocol.Ssh), Credentials = h.Credentials.Select(c => c.Id).ToList() })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new InventoryValidationException("jumpHostId", "The jump host no longer exists. Choose another.");
        if (!jump.HasSsh)
        {
            throw new InventoryValidationException("jumpHostId", "The jump host needs an SSH service.");
        }

        if (jump.JumpHostId is not null)
        {
            throw new InventoryValidationException("jumpHostId", "That host is itself reached through a jump host. Choose one NKeeper reaches directly.");
        }

        if (await db.Hosts.AnyAsync(h => h.JumpHostId == hostId, cancellationToken))
        {
            throw new InventoryValidationException("jumpHostId", "Other hosts are reached through this one, so it can't use a jump host itself.");
        }

        if (request.JumpCredentialId is { } credentialId && !jump.Credentials.Contains(credentialId))
        {
            throw new InventoryValidationException("jumpCredentialId", "That credential isn't one of the jump host's. Choose another.");
        }
    }

    /// <summary>The credentials named by CopyFromCredentialId, from hosts the user can manage.</summary>
    private async Task<Dictionary<Guid, HostCredential>> LoadCopySourcesAsync(HostRequest request, RequestUser user, CancellationToken cancellationToken)
    {
        var ids = request.Credentials.Select(c => c.CopyFromCredentialId).OfType<Guid>().Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        return await access.Manageable(user).AsNoTracking()
            .SelectMany(h => h.Credentials)
            .Where(c => ids.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, cancellationToken);
    }

    private void Apply(Host host, HostRequest request, Guid userId, Dictionary<Guid, HostCredential> copySources)
    {
        host.Name = request.Name.Trim();
        host.Hostname = InventoryText.TrimToNull(request.Hostname);
        host.IpAddress = NetworkAddress.TryNormalizeIp(request.IpAddress ?? string.Empty, out var ip) ? ip : null;
        host.MacAddress = NetworkAddress.TryNormalizeMac(request.MacAddress ?? string.Empty, out var mac) ? mac : null;
        host.Description = InventoryText.TrimToNull(request.Description);
        host.CpuCores = request.CpuCores;
        host.MemoryMiB = request.MemoryMiB;
        host.SerialNumber = InventoryText.TrimToNull(request.SerialNumber);
        host.ZabbixHostId = InventoryText.TrimToNull(request.ZabbixHostId);
        host.Interfaces = request.Interfaces is null ? host.Interfaces : HostInterfaces.FromRequest(request.Interfaces);
        host.JumpHostId = request.JumpHostId;
        host.JumpCredentialId = request.JumpHostId is null ? null : request.JumpCredentialId;
        ApplyVirtualMachine(host, request);
        host.UpdatedAtUtc = timeProvider.GetUtcNow();
        host.UpdatedByUserId = userId;

        ApplyServices(host, request.Services);
        foreach (var service in host.Services)
        {
            // Their IDs are set up front (credentials name them), which EF would take for existing rows.
            db.Entry(service).State = EntityState.Added;
        }

        ApplyTags(host, request.Tags);
        ApplyCredentials(host, request.Credentials, copySources);
    }

    /// <summary>The host's MS SQL services, by port and instance: services get new IDs at every save, so this tells new ones apart.</summary>
    private static HashSet<string> SqlServerKeys(Host host) =>
        [.. host.Services.Where(s => s.Protocol == ServiceProtocol.Ssms).Select(SqlServerKey)];

    private static string SqlServerKey(HostService service) => $"{service.Port}|{service.Instance?.ToUpperInvariant()}";

    private async Task AddSaCredentialsAsync(Host host, HashSet<string> previous, CancellationToken cancellationToken) =>
        AddSaCredentials(host, previous, (await InventoryLimits.ReadAsync(db, cancellationToken)).MaxCredentialsPerHost);

    /// <summary>
    /// Each MS SQL service added to the host gets an "sa" credential used with that service alone, with no
    /// password yet (it's set in the host editor), unless an sa credential already covers the service.
    /// Skipped when the host is at its credential limit.
    /// </summary>
    /// <param name="previous">The host's MS SQL services before the change (see <see cref="SqlServerKeys"/>).</param>
    /// <returns>Whether any was added.</returns>
    private static bool AddSaCredentials(Host host, HashSet<string> previous, int credentialLimit)
    {
        var added = false;
        foreach (var service in host.Services.Where(s => s.Protocol == ServiceProtocol.Ssms && !previous.Contains(SqlServerKey(s))).OrderBy(s => s.Position).ToList())
        {
            var covered = host.Credentials.Any(c =>
                string.Equals(c.Username, SaLogin, StringComparison.OrdinalIgnoreCase) && c.Domain is null && (c.ServiceIds is null || c.ServiceIds.Contains(service.Id)));
            if (covered || host.Credentials.Count >= credentialLimit)
            {
                continue;
            }

            host.Credentials.Add(new HostCredential
            {
                Username = SaLogin,
                ServiceIds = [service.Id],
                Position = host.Credentials.Count == 0 ? 0 : host.Credentials.Max(c => c.Position) + 1,
            });
            added = true;
        }

        return added;
    }

    private const string SaLogin = "sa";

    private static HashSet<string> IdracAddresses(Host host) =>
        [.. host.Services.Where(s => s.Protocol == ServiceProtocol.Idrac && s.Address is not null).Select(s => s.Address!)];

    /// <summary>Only virtual machines have a hypervisor. A link chosen by hand has no "seen by a scan" time.</summary>
    private static void ApplyVirtualMachine(Host host, HostRequest request)
    {
        host.IsVirtualMachine = request.IsVirtualMachine;
        var hypervisor = request.IsVirtualMachine ? request.HypervisorId : null;
        if (host.HypervisorId != hypervisor)
        {
            host.HypervisorId = hypervisor;
            host.HypervisorSeenAtUtc = null;
        }

        if (!request.IsVirtualMachine)
        {
            host.VirtualMachineId = null;
        }
    }

    private static void ApplyServices(Host host, IEnumerable<HostServiceRequest> services)
    {
        host.Services.Clear();
        host.Services.AddRange(services.Select((s, index) => new HostService
        {
            // Set now, so credentials saved with the host can name the services they're used with.
            Id = Guid.NewGuid(),
            Protocol = s.Protocol!.Value,
            Port = s.Port,
            Label = InventoryText.TrimToNull(s.Label),
            Position = index,
            RdpSecurity = s.Protocol == ServiceProtocol.Rdp && s.RdpSecurity is not RdpSecurityMode.Auto ? s.RdpSecurity : null,
            Address = s.Protocol == ServiceProtocol.Idrac ? NormalizeAddress(s.Address) : null,
            Instance = s.Protocol == ServiceProtocol.Ssms ? SqlServerInstance.Normalize(s.Instance) : s.Protocol == ServiceProtocol.Oracle ? InventoryText.TrimToNull(s.Instance) : null,
            Tools = ServiceTools.Normalize(s.Protocol!.Value, s.Tools),
        }));
    }

    /// <summary>An IP address in canonical form, or a trimmed hostname.</summary>
    private static string? NormalizeAddress(string? address)
    {
        var trimmed = InventoryText.TrimToNull(address);
        return trimmed is not null && NetworkAddress.TryNormalizeIp(trimmed, out var ip) ? ip : trimmed;
    }

    /// <summary>Replaces the tags, dropping case-insensitive duplicates and keeping the first spelling.</summary>
    private static void ApplyTags(Host host, IEnumerable<HostTagRequest> tags)
    {
        var requested = tags
            .Select(t => (Name: t.Name.Trim(), Value: t.Value?.Trim() ?? string.Empty, t.Inheritable))
            .Where(t => t.Name.Length > 0)
            .DistinctBy(t => (t.Name.ToUpperInvariant(), t.Value.ToUpperInvariant()))
            .ToList();

        // Keep rows that are unchanged so their IDs stay stable; remove and add the rest.
        host.Tags.RemoveAll(existing => !requested.Any(t => t.Name == existing.Name && t.Value == existing.Value));
        foreach (var (name, value, inheritable) in requested)
        {
            if (host.Tags.Find(t => t.Name == name && t.Value == value) is { } existing)
            {
                existing.Inheritable = inheritable;
            }
            else
            {
                host.Tags.Add(new HostTag { Name = name, Value = value, Inheritable = inheritable });
            }
        }
    }

    private void ApplyCredentials(Host host, HostCredentialRequest[] credentials, Dictionary<Guid, HostCredential> copySources)
    {
        var kept = new List<HostCredential>(credentials.Length);
        for (var index = 0; index < credentials.Length; index++)
        {
            var request = credentials[index];
            HostCredential credential;
            if (request.Id is { } id)
            {
                credential = host.Credentials.FirstOrDefault(c => c.Id == id)
                    ?? throw new InventoryValidationException(
                        $"credentials[{index}].id", "This credential no longer exists on the host. Reload and try again.");
            }
            else if (request.CopyFromCredentialId is { } sourceId)
            {
                // Hidden and missing credentials look the same, so nothing leaks about other hosts.
                var source = copySources.GetValueOrDefault(sourceId)
                    ?? throw new InventoryValidationException(
                        $"credentials[{index}].copyFromCredentialId", "The credential to copy no longer exists. Reload and try again.");
                credential = new HostCredential
                {
                    ProtectedPassword = source.ProtectedPassword,
                    ProtectedPrivateKey = source.ProtectedPrivateKey,
                    ProtectedSudoPassword = source.ProtectedSudoPassword,
                };
            }
            else
            {
                credential = new HostCredential();
            }

            credential.Label = InventoryText.TrimToNull(request.Label);
            credential.Username = InventoryText.TrimToNull(request.Username);
            credential.Domain = InventoryText.TrimToNull(request.Domain);
            credential.Notes = InventoryText.TrimToNull(request.Notes);
            credential.Position = index;
            // The services are the ones just saved with the host, in the request's order.
            var services = host.Services.OrderBy(s => s.Position).ToList();
            credential.ServiceIds = request.ServiceIndexes is { } chosen ? [.. chosen.Select(i => services[i].Id)] : null;

            // Secrets are stored exactly as entered (no trimming): whitespace can be significant.
            if (!string.IsNullOrEmpty(request.Password))
            {
                credential.ProtectedPassword = protector.Protect(request.Password);
            }
            else if (request.ClearPassword)
            {
                credential.ProtectedPassword = null;
            }

            if (!string.IsNullOrEmpty(request.PrivateKey))
            {
                credential.ProtectedPrivateKey = protector.Protect(request.PrivateKey);
            }
            else if (request.ClearPrivateKey)
            {
                credential.ProtectedPrivateKey = null;
            }

            if (!string.IsNullOrEmpty(request.SudoPassword))
            {
                credential.ProtectedSudoPassword = protector.Protect(request.SudoPassword);
            }
            else if (request.ClearSudoPassword)
            {
                credential.ProtectedSudoPassword = null;
            }

            kept.Add(credential);
        }

        host.Credentials.RemoveAll(existing => !kept.Contains(existing));
        host.Credentials.AddRange(kept.Where(c => !host.Credentials.Contains(c)));
    }
}
