using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NKeeper.Api.Access;
using NKeeper.Api.Auditing;
using NKeeper.Api.Contracts.Inventory;
using NKeeper.Api.Desktop;
using NKeeper.Api.Inventory;
using NKeeper.Api.Inventory.Scanning;
using NKeeper.Api.RemoteSessions;
using NKeeper.Api.Security;
using NKeeper.Api.Ssh;
using NKeeper.Infrastructure.Inventory;
using NKeeper.Infrastructure.Persistence;

namespace NKeeper.Api.Controllers;

/// <summary>
/// Inventory scans (Tasks ▸ Scan): they gather facts about a host for the user to review. Nothing
/// is saved here; the client applies the chosen findings with an ordinary host update. Scanning
/// needs Manage access to the host.
/// </summary>
[ApiController]
[Route("api/hosts/{id:guid}/scan")]
[Authorize]
public sealed class HostScanController(HostAccess access) : ControllerBase
{
    private const int DefaultSshPort = 22;

    /// <summary>The tag a Proxmox node's cluster is recorded in, e.g. <c>cluster: lab</c> (as the client applies it).</summary>
    private const string ClusterTag = "cluster";

    /// <summary>
    /// Internal scan: logs in over SSH and reads the host's own state (hostname, OS, MAC address,
    /// listening ports, local users). On the network it is a single SSH connection. Windows hosts
    /// are read over RPC (WMI), or, where only Remote Desktop reaches them, by signing in over RDP
    /// and running a read-only script there (<see cref="RdpCollection"/>).
    /// </summary>
    [Audit("host.scan", Detail = "internal")]
    [HttpPost("internal")]
    [ProducesResponseType<ScanResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ScanResponse>> Internal(Guid id, InternalScanRequest request, CancellationToken cancellationToken)
    {
        if (await RequireManageAsync(id, cancellationToken) is { } denied)
        {
            return denied;
        }

        var services = HttpContext.RequestServices;
        try
        {
            var resolver = services.GetRequiredService<SessionTargetResolver>();
            var user = RequestUser.From(User);
            var protocol = (await access.Visible(user).AsNoTracking().Where(h => h.Id == id).Select(h => h.Services).FirstOrDefaultAsync(cancellationToken))
                ?.OrderBy(s => s.Position).ElementAtOrDefault(request.ServiceIndex)?.Protocol;

            if (protocol == ServiceProtocol.Rdp)
            {
                var rdpTarget = await resolver.ResolveAsync(request with { HostId = id }, user, ServiceProtocol.Rdp, 3389, cancellationToken, request.Domain);
                SessionChecks.RefuseJumpHost(rdpTarget, "Scans over Remote Desktop");
                if (rdpTarget.Password is null)
                {
                    throw new SessionException(SessionErrorCodes.MissingSecret, "Remote Desktop needs a password, and this credential has none.");
                }

                var collection = services.GetRequiredService<RdpCollection>();
                var identity = await collection.VerifyCertificateAsync(rdpTarget, request.TrustFingerprint, user.Id, cancellationToken);
                return new ScanResponse("ready", await collection.RunAsync(rdpTarget, identity, cancellationToken), null);
            }

            if (protocol == ServiceProtocol.Rpc)
            {
                var windowsTarget = await resolver.ResolveAsync(request with { HostId = id }, user, ServiceProtocol.Rpc, 135, cancellationToken, request.Domain);
                SessionChecks.RefuseJumpHost(windowsTarget, "Windows (RPC) scans");
                if (windowsTarget.Password is null)
                {
                    throw new SessionException(SessionErrorCodes.MissingSecret, "This credential has no password.");
                }

                // System.Management on Windows; Impacket's DCOM client everywhere else.
                var windowsFindings = OperatingSystem.IsWindows()
                    ? await WindowsInternalScan.RunAsync(windowsTarget, cancellationToken)
                    : await ImpacketWmiScan.RunAsync(windowsTarget, cancellationToken);
                return new ScanResponse("ready", windowsFindings, null);
            }

            var target = await resolver
                .ResolveAsync(request with { HostId = id }, user, ServiceProtocol.Ssh, DefaultSshPort, cancellationToken);
            using var client = await SshCommandConnection.ConnectAsync(
                target, request.TrustFingerprint, User.GetUserId(), services.GetRequiredService<TrustedKeyStore>(), cancellationToken);
            // Audited before it runs: a scan stopped meanwhile doesn't undo the install.
            var beforeInstall = () => services.GetRequiredService<AuditLog>()
                .RecordAsync(new AuditEntry("host.install", id, $"ipmitool, if missing, and the IPMI driver · as {target.Username}"));
            var findings = await InternalScan.RunAsync(
                client, target.Address, request.ConnectionCaptureSeconds ?? ConnectionCapture.DefaultSeconds, request.InstallIpmitool ? beforeInstall : null, cancellationToken);
            // A hypervisor with no VMs left can still have hosts linked to it that are gone.
            var listsGuests = findings.IsKvmHost && !findings.GuestListIncomplete;
            List<GuestMatcher.Candidate>? candidates = null;
            if (findings.Guests.Count > 0 || findings.Neighbors.Count > 0 || findings.ClusterNodes.Count > 0 || listsGuests)
            {
                candidates = await CandidatesAsync(cancellationToken);
                var scannedName = candidates.FirstOrDefault(c => c.Id == id)?.Name ?? "the scanned host";
                var guests = findings.Guests.Count > 0 ? GuestMatcher.Match(id, findings.Guests, candidates) : findings.Guests;
                findings = findings with
                {
                    Guests = guests,
                    Neighbors = findings.Neighbors.Count > 0 ? NeighborMatcher.Match(id, scannedName, findings.Neighbors, candidates, new HostLocations(await UsesLocationTagsAsync(cancellationToken))) : findings.Neighbors,
                    MissingGuests = listsGuests ? GuestMatcher.Missing(id, guests, candidates) : [],
                    ClusterNodes = findings.ClusterNodes.Count > 0
                        ? ClusterNodeMatcher.Match(id, scannedName, findings.ClusterNodes, candidates, await TaggedAsync(ClusterTag, findings.ProxmoxCluster, cancellationToken))
                        : findings.ClusterNodes,
                };
            }

            if (findings.Connections.Count > 0)
            {
                // Only connections to the networks set in Settings ▸ Limits (all, when none are set).
                var db = HttpContext.RequestServices.GetRequiredService<NKeeperDbContext>();
                var networks = ConnectionNetworks.Parse((await InventoryLimits.ReadAsync(db, cancellationToken)).ConnectionNetworks);
                var inside = findings.Connections.Where(c => ConnectionNetworks.Includes(networks, c.TargetAddress)).ToList();
                findings = findings with { Connections = inside, ConnectionsOutsideNetworks = findings.Connections.Count - inside.Count };
                if (inside.Count > 0)
                {
                    findings = findings with { Connections = await RecordConnectionsAsync(id, findings, candidates, cancellationToken) };
                }
            }

            return new ScanResponse("ready", findings, null);
        }
        catch (HostKeyTrustRequiredException trust)
        {
            return new ScanResponse("trustRequired", null, new HostKeyPromptResponse(trust.Algorithm, trust.Fingerprint));
        }
        catch (SessionException ex)
        {
            return this.SessionFailure(ex);
        }
    }

    /// <summary>External scan: probes common TCP ports on the host's address from the NKeeper server.</summary>
    [Audit("host.scan", Detail = "external")]
    [HttpPost("external")]
    [ProducesResponseType<ScanResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ScanResponse>> External(Guid id, CancellationToken cancellationToken)
    {
        if (await RequireManageAsync(id, cancellationToken) is { } denied)
        {
            return denied;
        }

        var host = await access.Manageable(RequestUser.From(User)).AsNoTracking().Include(h => h.Services).FirstAsync(h => h.Id == id, cancellationToken);
        if (host.JumpHostId is not null)
        {
            return this.SessionFailure(new SessionException(
                SessionErrorCodes.ConnectionFailed, "External scans probe the host's address from the NKeeper server directly, and this host is reached through a jump host. Use an internal scan."));
        }

        try
        {
            var scanner = HttpContext.RequestServices.GetRequiredService<ExternalScan>();
            return new ScanResponse("ready", await scanner.ScanAsync(host, cancellationToken), null);
        }
        catch (SessionException ex)
        {
            return this.SessionFailure(ex);
        }
    }

    /// <summary>
    /// Records the scan's outgoing connections on the hosts that made them: the scanned host's own, and
    /// each guest's on the host it matched, when the user may manage that host. A guest NKeeper doesn't
    /// have (or one the user may only see) is left unrecorded.
    /// </summary>
    /// <returns>The connections, each with the host it was recorded on.</returns>
    private async Task<List<ScannedConnection>> RecordConnectionsAsync(
        Guid id, ScanFindings findings, List<GuestMatcher.Candidate>? candidates, CancellationToken cancellationToken)
    {
        candidates ??= findings.Connections.Any(c => c.VirtualMachineId is not null) ? await CandidatesAsync(cancellationToken) : [];
        var byId = candidates.ToDictionary(c => c.Id);
        var guests = findings.Guests.Where(g => g.GuestHostId is not null).DistinctBy(g => g.VirtualMachineId).ToDictionary(g => g.VirtualMachineId, g => g.GuestHostId!.Value);
        var scannedName = byId.GetValueOrDefault(id)?.Name
            ?? await access.Visible(RequestUser.From(User)).Where(h => h.Id == id).Select(h => h.Name).FirstAsync(cancellationToken);

        var resolved = findings.Connections.Select(c =>
        {
            if (c.VirtualMachineId is null)
            {
                return c with { HostId = id, HostName = scannedName };
            }

            return guests.TryGetValue(c.VirtualMachineId, out var hostId) && byId.TryGetValue(hostId, out var host) && host.CanManage
                ? c with { HostId = host.Id, HostName = host.Name }
                : c;
        }).ToList();

        var db = HttpContext.RequestServices.GetRequiredService<NKeeperDbContext>();
        var now = HttpContext.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        await ConnectionStore.RecordAsync(db, [.. resolved.Where(c => c.HostId is not null).Select(c => (c.HostId!.Value, c))], now, cancellationToken);
        return resolved;
    }

    /// <summary>The hosts the user can see, for matching a hypervisor's guests (and its other nodes).</summary>
    private async Task<List<GuestMatcher.Candidate>> CandidatesAsync(CancellationToken cancellationToken)
    {
        var user = RequestUser.From(User);
        var manageable = await access.ManageableAsync(user, cancellationToken);
        var hosts = await access.Visible(user).AsNoTracking()
            .Select(h => new { h.Id, h.Name, h.Hostname, h.IpAddress, h.MacAddress, h.IsVirtualMachine, h.HypervisorId, h.VirtualMachineId, h.CpuCores, h.MemoryMiB, h.Interfaces })
            .ToListAsync(cancellationToken);
        var locationTags = await LocationTagsAsync(cancellationToken);
        var tagged = new Dictionary<Guid, (Guid? Hypervisor, IReadOnlyList<HostTag> Tags)>();
        if (locationTags.Count > 0)
        {
            var upper = locationTags.Select(t => t.ToUpperInvariant()).ToList();
            var tags = (await access.Visible(user).AsNoTracking().SelectMany(h => h.Tags).Where(t => upper.Contains(t.Name.ToUpper())).ToListAsync(cancellationToken)).ToLookup(t => t.HostId);
            tagged = hosts.ToDictionary(h => h.Id, h => (h.IsVirtualMachine ? h.HypervisorId : null, (IReadOnlyList<HostTag>)[.. tags[h.Id]]));
        }

        IReadOnlyList<(string, string)>? LocationOf(Guid hostId) =>
            locationTags.Count == 0 ? null : HostLocations.Effective(hostId, locationTags, id => tagged.TryGetValue(id, out var found) ? found : null);

        return [.. hosts.Select(h => new GuestMatcher.Candidate(
            h.Id, h.Name, h.Hostname, h.MacAddress, h.IsVirtualMachine, h.HypervisorId, h.VirtualMachineId, manageable?.Contains(h.Id) ?? true, h.CpuCores, h.MemoryMiB, h.IpAddress, h.Interfaces, LocationOf(h.Id)))];
    }

    /// <summary>The tags that say where a host is (Settings ▸ Limits); none when addresses are unique.</summary>
    private async Task<IReadOnlyList<string>> LocationTagsAsync(CancellationToken cancellationToken) =>
        (await InventoryLimits.ReadAsync(HttpContext.RequestServices.GetRequiredService<NKeeperDbContext>(), cancellationToken)).LocationTagNames();

    private async Task<bool> UsesLocationTagsAsync(CancellationToken cancellationToken) => (await LocationTagsAsync(cancellationToken)).Count > 0;

    /// <summary>The visible hosts with the tag <paramref name="name"/>: <paramref name="value"/>; none without a value.</summary>
    // Runs as SQL: ToUpper() becomes upper(), whereas string.Equals(..., StringComparison) can't be translated.
#pragma warning disable CA1862
    private async Task<HashSet<Guid>> TaggedAsync(string name, string? value, CancellationToken cancellationToken) =>
        value is null ? [] : [.. await access.Visible(RequestUser.From(User)).AsNoTracking()
            .Where(h => h.Tags.Any(t => t.Name.ToUpper() == name.ToUpper() && t.Value == value))
            .Select(h => h.Id)
            .ToListAsync(cancellationToken)];
#pragma warning restore CA1862

    /// <returns>Null when the user may manage the host; otherwise the response to send.</returns>
    private async Task<ActionResult?> RequireManageAsync(Guid id, CancellationToken cancellationToken) =>
        await access.GetPermissionAsync(id, RequestUser.From(User), cancellationToken) switch
        {
            HostPermission.Manage => null,
            HostPermission.None => NotFound(),
            _ => throw new HostAccessDeniedException(),
        };
}
