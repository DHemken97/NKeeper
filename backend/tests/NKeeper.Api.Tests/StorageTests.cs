using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using NKeeper.Api.Contracts.Inventory;
using NKeeper.Api.Diagnostics;
using NKeeper.Api.Storage;
using NKeeper.Api.Tests.Infrastructure;

namespace NKeeper.Api.Tests;

/// <summary>
/// A host's iSCSI sessions, multipath maps and DRBD resources over SSH, read from and changed with
/// (fake) iscsiadm, multipath, drbdadm and drbdsetup run with sudo, and audited.
/// </summary>
public sealed class StorageTests(PostgresServerFixture postgres, StorageServerFixture san) : IAsyncLifetime, IClassFixture<StorageServerFixture>
{
    private const string Disk1 = "iqn.2003-01.org.example.san:disk1";
    private const string Disk2 = "iqn.2003-01.org.example.san:disk2";
    private const string Disk3 = "iqn.2003-01.org.example.san:disk3";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private NKeeperApiFactory _factory = null!;
    private HttpClient _client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        san.SkipIfUnavailable();
        await san.ResetAsync();
        _factory = new NKeeperApiFactory(await postgres.CreateDatabaseAsync(Ct));
        (_client, _) = await SignedInCookies.SignInAsync(_factory, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }
    }

    [Fact]
    public async Task Status_AsksToTrustTheHostKey_ThenDetectsIscsiMultipathAndDrbd()
    {
        var host = await CreateHostAsync();

        var first = await PostAsync("/api/storage/status", Request(host));
        Assert.Equal("trustRequired", first.GetProperty("status").GetString());
        var answer = await PostAsync("/api/storage/status", Request(host, trust: first.GetProperty("hostKey").GetProperty("fingerprint").GetString()));
        var storage = Storage(answer);

        var iscsi = storage.Iscsi!;
        Assert.Equal("iqn.1993-08.org.debian:01:san-test", iscsi.InitiatorName);
        var session = Assert.Single(iscsi.Sessions);
        Assert.Equal((Disk1, "10.0.0.5:3260", "LOGGED_IN", "sdb"), (session.Target, session.Portal, session.State, string.Join(',', session.Disks)));
        Assert.Equal([new IscsiNode(Disk1, "10.0.0.5:3260", true), new IscsiNode(Disk2, "10.0.0.5:3260", false)], iscsi.Nodes);

        // A map without an alias is named by its WWID.
        Assert.Equal(["36001405bbbbbbbbbbbbbbbbbbbbbbbbb", "mpatha"], storage.Multipath!.Select(m => m.Name));
        var mpatha = storage.Multipath![1];
        Assert.Equal(("36001405aaaaaaaaaaaaaaaaaaaaaaaaa", "dm-0", "LIO-ORG,disk01", "10G"), (mpatha.Wwid, mpatha.DmDevice, mpatha.Product, mpatha.Size));
        Assert.Equal(
            [new MultipathPath("3:0:0:0", "sdb", "active", "ready", "running"), new MultipathPath("4:0:0:0", "sdc", "failed", "faulty", "offline")],
            mpatha.Paths);

        // r1 is configured but down.
        Assert.Equal(["r0", "r1"], storage.Drbd!.Select(r => r.Name));
        var r0 = storage.Drbd![0];
        Assert.Equal((true, "Secondary"), (r0.Up, r0.Role));
        Assert.Equal([new DrbdVolume(0, 0, "UpToDate")], r0.Volumes);
        var peer = Assert.Single(r0.Peers);
        Assert.Equal(("node2", "Connected", "Secondary"), (peer.Name, peer.ConnectionState, peer.Role));
        Assert.Equal([new DrbdPeerVolume(0, "SyncSource", "Inconsistent", 42.5)], peer.Volumes);
        var r1 = storage.Drbd![1];
        Assert.Equal(("r1", false, (string?)null, 0, 0), (r1.Name, r1.Up, r1.Role, r1.Volumes.Count, r1.Peers.Count));
    }

    [Fact]
    public async Task Iscsi_DiscoversLogsInAndLogsOut_AndAuditsEachAction()
    {
        var host = await CreateTrustedHostAsync();

        var discovered = await ActAsync(host, StorageActions.IscsiDiscover, portal: "10.0.0.9");
        Assert.Equal("Found 1 target, 1 new.", discovered.GetProperty("message").GetString());
        Assert.Contains(new IscsiNode(Disk3, "10.0.0.9:3260", false), Storage(discovered).Iscsi!.Nodes);

        var login = await ActAsync(host, StorageActions.IscsiLogin, target: Disk3, portal: "10.0.0.9:3260,1");
        Assert.Equal($"Logged in to {Disk3} at 10.0.0.9:3260; its disks here: sdc.", login.GetProperty("message").GetString());
        var loggedIn = Storage(login);
        Assert.Equal([Disk1, Disk3], loggedIn.Iscsi!.Sessions.Select(s => s.Target));

        var loggedOut = Storage(await ActAsync(host, StorageActions.IscsiLogout, target: Disk1, portal: "10.0.0.5:3260"));
        Assert.Equal([Disk3], loggedOut.Iscsi!.Sessions.Select(s => s.Target));
        Assert.Contains(new IscsiNode(Disk1, "10.0.0.5:3260", false), loggedOut.Iscsi.Nodes);

        var audit = await _client.GetFromJsonAsync<JsonElement>("/api/audit/events?category=storage", Ct);
        Assert.Equal(
            [$"iSCSI logout · {Disk1} · 10.0.0.5:3260", $"iSCSI login · {Disk3} · 10.0.0.9:3260", "iSCSI discovery · 10.0.0.9"],
            audit.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("detail").GetString()));
    }

    [Fact]
    public async Task Iscsi_RefusesTargetsTheHostDoesntKnow_AndExplainsWhatTheToolSaid()
    {
        var host = await CreateTrustedHostAsync();

        var unknown = await ActResponseAsync(host, StorageActions.IscsiLogin, target: Disk3, portal: "10.0.0.9:3260");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Contains("Discover it first", await unknown.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        var already = await ActResponseAsync(host, StorageActions.IscsiLogin, target: Disk1, portal: "10.0.0.5:3260");
        Assert.Contains("already logged in", await already.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        var refused = await ActResponseAsync(host, StorageActions.IscsiDiscover, portal: "10.0.0.66:3260");
        Assert.Equal(HttpStatusCode.BadGateway, refused.StatusCode);
        Assert.Equal(
            "iSCSI discovery · 10.0.0.66:3260 failed: iscsiadm: cannot make connection to 10.0.0.66:3260: Connection refused.",
            (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task ALoginTheSanRedirects_IsKnownByThePortalItWasMadeThrough()
    {
        const string nimble = "iqn.2007-11.com.nimblestorage:vol1-v03854e0c5f768377.000004be.5cf3cd7b";
        var host = await CreateTrustedHostAsync();
        await ActAsync(host, StorageActions.IscsiDiscover, portal: "10.0.0.7");

        // The array connects the session to its data address, 10.0.1.7.
        var login = await ActAsync(host, StorageActions.IscsiLogin, target: nimble, portal: "10.0.0.7:3260,2460");
        Assert.Equal($"Logged in to {nimble} at 10.0.0.7:3260; its disks here: sdc.", login.GetProperty("message").GetString());
        var session = Storage(login).Iscsi!.Sessions.Single(s => s.Target == nimble);
        Assert.Equal(("10.0.0.7:3260", "10.0.1.7:3260"), (session.Portal, Assert.Single(session.ConnectedTo!)));
        Assert.Contains(new IscsiNode(nimble, "10.0.0.7:3260", true), Storage(login).Iscsi!.Nodes);

        // Migrations check sessions the same way.
        Assert.Equal(0, await san.ExecAsync("p=''; " + NKeeper.Api.Migration.MigrationJob.IscsiSession(nimble, "10.0.0.7:3260")));
        Assert.NotEqual(0, await san.ExecAsync("p=''; " + NKeeper.Api.Migration.MigrationJob.IscsiSession(nimble, "10.0.1.7:3260")));

        var loggedOut = Storage(await ActAsync(host, StorageActions.IscsiLogout, target: nimble, portal: "10.0.0.7:3260"));
        Assert.DoesNotContain(loggedOut.Iscsi!.Sessions, s => s.Target == nimble);
    }

    [Fact]
    public async Task ALoginThatExitsCleanlyButDoesntLogIn_IsReportedAsFailed()
    {
        var host = await CreateTrustedHostAsync();
        await san.MakeLoginsSilentAsync();

        var response = await ActResponseAsync(host, StorageActions.IscsiLogin, target: Disk2, portal: "10.0.0.5:3260");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(
            $"iSCSI login · {Disk2} · 10.0.0.5:3260 didn't take effect: the host has no session to {Disk2} at 10.0.0.5:3260 afterwards. The tool printed nothing and reported success.",
            (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("detail").GetString());
    }

    [Theory]
    [InlineData("10.0.0.9; reboot")]
    [InlineData("10.0.0.9' && reboot '")]
    [InlineData("$(reboot)")]
    [InlineData("-p 10.0.0.9")]
    public async Task Discovery_RefusesPortalsThatArentAnAddress(string portal)
    {
        var host = await CreateTrustedHostAsync();

        var response = await ActResponseAsync(host, StorageActions.IscsiDiscover, portal: portal);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Enter the portal", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Multipath_FlushesAMap_AndReportsAMapInUse()
    {
        var host = await CreateTrustedHostAsync();

        var flushed = Storage(await ActAsync(host, StorageActions.MultipathFlush, name: "mpatha"));
        Assert.Equal(["36001405bbbbbbbbbbbbbbbbbbbbbbbbb"], flushed.Multipath!.Select(m => m.Name));

        var inUse = await ActResponseAsync(host, StorageActions.MultipathFlush, name: "36001405bbbbbbbbbbbbbbbbbbbbbbbbb");
        Assert.Equal(HttpStatusCode.BadGateway, inUse.StatusCode);
        Assert.Contains("map in use", await inUse.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        var gone = await ActResponseAsync(host, StorageActions.MultipathFlush, name: "mpatha");
        Assert.Equal(HttpStatusCode.BadRequest, gone.StatusCode);

        Assert.NotNull(Storage(await ActAsync(host, StorageActions.MultipathReload)).Multipath);
    }

    [Fact]
    public async Task Multipath_RenamesAMapWithoutAConfiguredBlock_ThroughItsOwnFile_AndAgain()
    {
        var host = await CreateTrustedHostAsync();
        const string Own = "/etc/multipath/conf.d/nkeeper-alias-36001405aaaaaaaaaaaaaaaaaaaaaaaaa.conf";

        var renamed = await RenameAsync(host, "mpatha", "db01");
        Assert.Equal("Renamed mpatha to db01 and reloaded the maps. It's now /dev/mapper/db01.", renamed.GetProperty("message").GetString());
        var map = Storage(renamed).Multipath!.Single(m => m.Wwid == "36001405aaaaaaaaaaaaaaaaaaaaaaaaa");
        Assert.Equal(("db01", "dm-0"), (map.Name, map.DmDevice));
        Assert.Equal(0, await san.ExecAsync($"grep -q 'alias db01' {Own}"));

        // Its own file now has the block, so a second rename edits that instead of adding another.
        Assert.Contains(Storage(await RenameAsync(host, "db01", "db02")).Multipath!, m => m.Name == "db02");
        Assert.Equal(0, await san.ExecAsync($"grep -q 'alias db02' {Own} && ! grep -q db01 {Own}"));

        // A map named by its WWID gets its first alias, and survives a reload.
        await RenameAsync(host, "36001405bbbbbbbbbbbbbbbbbbbbbbbbb", "db03");
        var reloaded = Storage(await ActAsync(host, StorageActions.MultipathReload));
        Assert.Equal(["db02", "db03"], reloaded.Multipath!.Select(m => m.Name));

        var audit = await _client.GetFromJsonAsync<JsonElement>("/api/audit/events?category=storage", Ct);
        Assert.Contains("Multipath rename · db01 → db02", audit.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("detail").GetString()));
    }

    [Fact]
    public async Task Multipath_RenameEditsTheBlockInTheHostsConfiguration_AndLeavesTheRestOfIt()
    {
        var host = await CreateTrustedHostAsync();
        Assert.Equal(0, await san.ExecAsync(
            "printf 'defaults {\\n\\tuser_friendly_names yes\\n}\\n# multipath { wwid 36001405aaaaaaaaaaaaaaaaaaaaaaaaa }\\n"
            + "multipaths {\\n\\tmultipath {\\n\\t\\twwid \"36001405aaaaaaaaaaaaaaaaaaaaaaaaa\"\\n\\t\\talias \"mpatha\"\\n\\t\\tno_path_retry 5\\n\\t}\\n"
            + "\\tmultipath {\\n\\t\\twwid 36001405other\\n\\t\\talias keepme\\n\\t}\\n}\\n' > /etc/multipath.conf && chmod 640 /etc/multipath.conf"));

        Assert.Contains(Storage(await RenameAsync(host, "mpatha", "db01")).Multipath!, m => m.Name == "db01");

        Assert.Equal(0, await san.ExecAsync(
            "printf 'defaults {\\n\\tuser_friendly_names yes\\n}\\n# multipath { wwid 36001405aaaaaaaaaaaaaaaaaaaaaaaaa }\\n"
            + "multipaths {\\n\\tmultipath {\\n\\t\\twwid \"36001405aaaaaaaaaaaaaaaaaaaaaaaaa\"\\n\\t\\talias db01\\n\\t\\tno_path_retry 5\\n\\t}\\n"
            + "\\tmultipath {\\n\\t\\twwid 36001405other\\n\\t\\talias keepme\\n\\t}\\n}\\n' | cmp - /etc/multipath.conf"
            + " && [ \"$(stat -c %a /etc/multipath.conf)\" = 640 ] && [ ! -e /etc/multipath/conf.d ]"));

        // A block without an alias gets one, under its WWID.
        Assert.Equal(0, await san.ExecAsync(
            "printf 'multipaths {\\n  multipath {\\n    wwid 36001405bbbbbbbbbbbbbbbbbbbbbbbbb\\n    no_path_retry 5\\n  }\\n}\\n' > /etc/multipath.conf"));
        await RenameAsync(host, "36001405bbbbbbbbbbbbbbbbbbbbbbbbb", "db03");
        Assert.Equal(0, await san.ExecAsync(
            "printf 'multipaths {\\n  multipath {\\n    wwid 36001405bbbbbbbbbbbbbbbbbbbbbbbbb\\n    alias db03\\n    no_path_retry 5\\n  }\\n}\\n' | cmp - /etc/multipath.conf"));
    }

    [Theory]
    [InlineData("bad name", HttpStatusCode.BadRequest, "1 to 64 letters")]
    [InlineData("x'; reboot; '", HttpStatusCode.BadRequest, "1 to 64 letters")]
    [InlineData("-f", HttpStatusCode.BadRequest, "1 to 64 letters")]
    [InlineData("mpatha", HttpStatusCode.BadRequest, "already called")]
    [InlineData("36001405bbbbbbbbbbbbbbbbbbbbbbbbb", HttpStatusCode.BadRequest, "Another multipath map")]
    public async Task Multipath_RefusesABadNewName(string newName, HttpStatusCode expected, string message)
    {
        var host = await CreateTrustedHostAsync();

        var response = await RenameResponseAsync(host, "mpatha", newName);

        Assert.Equal(expected, response.StatusCode);
        Assert.Contains(message, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("mkdir -p /etc/multipath && echo 'taken 36001405other' > /etc/multipath/bindings", "bound to another WWID")]
    [InlineData("printf 'multipaths {\\n\\tmultipath {\\n\\t\\twwid 36001405other\\n\\t\\talias taken\\n\\t}\\n}\\n' > /etc/multipath.conf", "alias of another WWID")]
    public async Task Multipath_RefusesANameTheConfigurationGivesAnotherWwid(string setup, string message)
    {
        var host = await CreateTrustedHostAsync();
        Assert.Equal(0, await san.ExecAsync(setup));

        var response = await RenameResponseAsync(host, "mpatha", "taken");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains(message, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(0, await san.ExecAsync("[ ! -e /etc/multipath/conf.d ]"));
    }

    [Theory]
    [InlineData("daemon-only")]
    [InlineData("reload-errors")]
    public async Task Multipath_RenameIsJudgedByTheMapsName_NotByWhichToolAppliedIt(string behaviour)
    {
        var host = await CreateTrustedHostAsync();
        Assert.Equal(0, await san.ExecAsync($"touch /var/lib/fake-multipath/{behaviour}"));

        var renamed = await RenameAsync(host, "mpatha", "db01");

        Assert.Contains(Storage(renamed).Multipath!, m => m.Name == "db01");
        Assert.Equal(0, await san.ExecAsync("grep -q 'alias db01' /etc/multipath/conf.d/nkeeper-alias-36001405aaaaaaaaaaaaaaaaaaaaaaaaa.conf"));
    }

    [Fact]
    public async Task AFailedAction_IsInTheDiagnosticsFile_WithoutWhatItActedOn()
    {
        var diagnostics = _factory.Services.GetRequiredService<DiagnosticsLog>();
        diagnostics.Update(enabled: true, DiagnosticsLog.MinMegabytes);
        var host = await CreateTrustedHostAsync();
        Assert.Equal(0, await san.ExecAsync("cd /var/lib/fake-multipath && touch refuse-reload daemon-down"));

        Assert.Equal(HttpStatusCode.BadGateway, (await RenameResponseAsync(host, "mpatha", "db01")).StatusCode);

        diagnostics.Status();
        using var file = new FileStream(
            Path.Combine(_factory.DiagnosticsDirectory, DiagnosticsLog.CurrentFileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        var error = (await reader.ReadToEndAsync(Ct)).Split('\n').Single(line => line.Contains("\"area\":\"storage\"", StringComparison.Ordinal));
        Assert.Contains("device or resource busy", error, StringComparison.Ordinal);
        Assert.Contains(StorageActions.MultipathRename, error, StringComparison.Ordinal);
        Assert.DoesNotContain("mpatha", error, StringComparison.Ordinal);
        Assert.DoesNotContain("db01", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("refuse-reload daemon-down", "device or resource busy")]
    [InlineData("ignore-aliases", "didn't take the new name")]
    public async Task Multipath_PutsTheConfigurationBack_WhenARenameDoesntTakeEffect(string faults, string message)
    {
        var host = await CreateTrustedHostAsync();
        const string Before = "printf 'multipaths {\\n\\tmultipath {\\n\\t\\twwid 36001405aaaaaaaaaaaaaaaaaaaaaaaaa\\n\\t\\talias mpatha\\n\\t}\\n}\\n'";
        Assert.Equal(0, await san.ExecAsync($"{Before} > /etc/multipath.conf && cd /var/lib/fake-multipath && touch {faults}"));

        var edited = await RenameResponseAsync(host, "mpatha", "db01");
        Assert.Equal(HttpStatusCode.BadGateway, edited.StatusCode);
        Assert.Contains(message, await edited.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(0, await san.ExecAsync($"{Before} | cmp - /etc/multipath.conf"));

        // A file NKeeper added for a map without a block is removed again.
        var added = await RenameResponseAsync(host, "36001405bbbbbbbbbbbbbbbbbbbbbbbbb", "db03");
        Assert.Equal(HttpStatusCode.BadGateway, added.StatusCode);
        Assert.Equal(0, await san.ExecAsync("[ ! -e /etc/multipath/conf.d/nkeeper-alias-36001405bbbbbbbbbbbbbbbbbbbbbbbbb.conf ]"));
    }

    [Fact]
    public async Task Drbd_BringsResourcesUp_ChangesRoles_AndConnections()
    {
        var host = await CreateTrustedHostAsync();

        var up = Storage(await ActAsync(host, StorageActions.DrbdUp, name: "r1"));
        Assert.Equal((true, "Secondary"), (up.Drbd![1].Up, up.Drbd[1].Role));

        var primary = Storage(await ActAsync(host, StorageActions.DrbdPrimary, name: "r0"));
        Assert.Equal("Primary", primary.Drbd![0].Role);

        var disconnected = Storage(await ActAsync(host, StorageActions.DrbdDisconnect, name: "r0"));
        Assert.Equal("StandAlone", disconnected.Drbd![0].Peers[0].ConnectionState);

        var down = Storage(await ActAsync(host, StorageActions.DrbdDown, name: "r1"));
        Assert.False(down.Drbd![1].Up);

        var unknown = await ActResponseAsync(host, StorageActions.DrbdUp, name: "r9");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Contains("no DRBD resource", await unknown.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutRoot_ExplainsThatSudoIsNeeded()
    {
        var host = await CreateTrustedHostAsync();
        await san.RemoveSudoAsync();

        var response = await _client.SendJsonAsync(HttpMethod.Post, "/api/storage/status", Request(host), Ct);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var message = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("needs root", message, StringComparison.Ordinal);
        Assert.Contains("this user isn't allowed to use sudo on this host", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASudoThatAsksForAPassword_IsGivenTheSavedLoginPassword()
    {
        var host = await CreateTrustedHostAsync();
        await san.RequireSudoPasswordAsync();

        var storage = Storage(await PostAsync("/api/storage/status", Request(host)));
        Assert.Equal("iqn.1993-08.org.debian:01:san-test", storage.Iscsi!.InitiatorName);

        // Actions run as root the same way.
        var down = Storage(await ActAsync(host, StorageActions.DrbdDown, name: "r0"));
        Assert.False(down.Drbd![0].Up);
    }

    [Theory]
    [InlineData("Use", false)]
    [InlineData("Manage", true)]
    public async Task TheSavedPassword_GivesRoot_OnlyToThoseWhoMayManageTheHost(string level, bool root)
    {
        var host = await CreateTrustedHostAsync();
        await san.RequireSudoPasswordAsync();
        await _factory.CreateUserAsync("bob", "bob@nkeeper.test", "Bob-Passw0rd-123");
        var users = await _client.GetFromJsonAsync<List<JsonElement>>("/api/users", Ct);
        var bobId = users!.Single(u => u.GetProperty("userName").GetString() == "bob").GetProperty("id").GetString();
        (await _client.SendJsonAsync(HttpMethod.Put, $"/api/users/{bobId}/grants", new { grants = new[] { new { hostId = host.Id, level } } }, Ct)).EnsureSuccessStatusCode();
        using var bob = _factory.CreateDefaultClient(new Microsoft.AspNetCore.Mvc.Testing.Handlers.CookieContainerHandler(new System.Net.CookieContainer()));
        (await bob.LoginAsync("bob", "Bob-Passw0rd-123", Ct)).EnsureSuccessStatusCode();

        var response = await bob.SendJsonAsync(HttpMethod.Post, "/api/storage/status", Request(host), Ct);

        // Use-only: the tools work only with what the login may do without the password, as before.
        Assert.Equal(root ? HttpStatusCode.OK : HttpStatusCode.BadGateway, response.StatusCode);
        if (!root)
        {
            Assert.Contains("needs root", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ASudoThatDoesntAskForThePassword_IsNotSentIt()
    {
        var host = await CreateTrustedHostAsync();
        // No password for the shell only: "sudo -n true" fails, so NKeeper would otherwise send the password.
        Assert.Equal(0, await san.ExecAsync(
            $"echo '{StorageServerFixture.UserName} ALL=(ALL) ALL' > /etc/sudoers.d/nkeeper-test"
            + $" && echo '{StorageServerFixture.UserName} ALL=(ALL) NOPASSWD: /bin/sh, /bin/bash, /bin/ash' >> /etc/sudoers.d/nkeeper-test"));

        var response = await _client.SendJsonAsync(HttpMethod.Post, "/api/storage/status", Request(host), Ct);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var message = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("didn't ask for the password, so NKeeper doesn't send it", message, StringComparison.Ordinal);
        Assert.DoesNotContain(StorageServerFixture.Password, message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACredentialsSudoPassword_IsUsedInsteadOfItsLoginPassword()
    {
        var host = await CreateTrustedHostAsync(sudoPassword: "Not-The-Right-One");
        await san.RequireSudoPasswordAsync();

        var response = await _client.SendJsonAsync(HttpMethod.Post, "/api/storage/status", Request(host), Ct);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("sudo didn't accept the saved password", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.True(host.Credentials[0].HasSudoPassword);
    }

    [Fact]
    public async Task UnknownActions_AreRefused()
    {
        var host = await CreateTrustedHostAsync();

        var response = await ActResponseAsync(host, "drbd.invalidate", name: "r0");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static StorageStatus Storage(JsonElement answer) => answer.GetProperty("storage").Deserialize<StorageStatus>(Json)!;

    private static object Request(HostResponse host, string? trust = null) =>
        new { hostId = host.Id, serviceIndex = 0, credentialId = host.Credentials[0].Id, trustFingerprint = trust };

    private async Task<JsonElement> ActAsync(HostResponse host, string action, string? target = null, string? portal = null, string? name = null)
    {
        var response = await ActResponseAsync(host, action, target, portal, name);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private Task<HttpResponseMessage> ActResponseAsync(HostResponse host, string action, string? target = null, string? portal = null, string? name = null) =>
        _client.SendJsonAsync(
            HttpMethod.Post, "/api/storage/action",
            new { hostId = host.Id, serviceIndex = 0, credentialId = host.Credentials[0].Id, action, target, portal, name }, Ct);

    private async Task<JsonElement> RenameAsync(HostResponse host, string name, string newName)
    {
        var response = await RenameResponseAsync(host, name, newName);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private Task<HttpResponseMessage> RenameResponseAsync(HostResponse host, string name, string newName) =>
        _client.SendJsonAsync(
            HttpMethod.Post, "/api/storage/action",
            new { hostId = host.Id, serviceIndex = 0, credentialId = host.Credentials[0].Id, action = StorageActions.MultipathRename, name, newName }, Ct);

    private async Task<JsonElement> PostAsync(string path, object body)
    {
        var response = await _client.SendJsonAsync(HttpMethod.Post, path, body, Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private async Task<HostResponse> CreateHostAsync(string? sudoPassword = null)
    {
        var response = await _client.SendJsonAsync(HttpMethod.Post, "/api/hosts", new
        {
            name = $"san-{Guid.NewGuid():N}",
            ipAddress = StorageServerFixture.Address,
            services = new[] { new { protocol = "Ssh", port = (int?)san.Port } },
            credentials = new[] { new { username = StorageServerFixture.UserName, password = StorageServerFixture.Password, sudoPassword } },
        }, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<HostResponse>(Json, Ct))!;
    }

    private async Task<HostResponse> CreateTrustedHostAsync(string? sudoPassword = null)
    {
        var host = await CreateHostAsync(sudoPassword);
        var first = await PostAsync("/api/storage/status", Request(host));
        await PostAsync("/api/storage/status", Request(host, trust: first.GetProperty("hostKey").GetProperty("fingerprint").GetString()));
        return host;
    }
}
