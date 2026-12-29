using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NKeeper.Api.Contracts.Inventory;
using NKeeper.Api.RemoteSessions;
using NKeeper.Api.Tests.Infrastructure;
using NKeeper.Infrastructure.Inventory;
using NKeeper.Infrastructure.Persistence;

namespace NKeeper.Api.Tests;

/// <summary>RDP sessions through a real guacd to a real xrdp server, with PostgreSQL.</summary>
public sealed class RdpSessionTests(PostgresServerFixture postgres, RdpServerFixture rdp) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private NKeeperApiFactory _factory = null!;
    private HttpClient _client = null!;
    private CookieContainer _cookies = null!;
    private readonly string _driveFolder = Guid.NewGuid().ToString("N")[..12];

    private string DriveDirectory => Path.Combine(rdp.DriveDirectory, _driveFolder);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        rdp.SkipIfUnavailable();
        _factory = new NKeeperApiFactory(
            await postgres.CreateDatabaseAsync(Ct),
            settings: new Dictionary<string, string>
            {
                ["Guacd:Host"] = RdpServerFixture.Address,
                ["Guacd:Port"] = rdp.GuacdHostPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Guacd:DriveDirectory"] = DriveDirectory,
                ["Guacd:DrivePath"] = $"{RdpServerFixture.GuacdDrivePath}/{_driveFolder}",
            });
        (_client, _cookies) = await SignedInCookies.SignInAsync(_factory, Ct);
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
    public async Task FirstConnection_AsksToTrustTheCertificate_ThenStreamsTheDesktop()
    {
        var host = await CreateHostAsync(security: "Tls");

        await using (var session = await StartAsync(host))
        {
            await session.ExpectAsync("status", Ct);
            var prompt = await session.ExpectAsync("hostKey", Ct);
            Assert.Equal("unknown", prompt.GetProperty("status").GetString());
            Assert.Equal("certificate", prompt.GetProperty("kind").GetString());
            Assert.Equal(rdp.CertificateFingerprint, prompt.GetProperty("fingerprint").GetString());
            Assert.Contains("nkeeper-xrdp-test", prompt.GetProperty("subject").GetString(), StringComparison.Ordinal);

            await session.SendJsonAsync(new { type = "hostKeyDecision", trust = true }, Ct);
            await session.ExpectAsync("connected", Ct);
            await session.WaitForInstructionAsync("ready", Ct);
            await session.WaitForInstructionAsync("img", Ct);
            Assert.Null(session.GuacamoleError);
        }

        var key = Assert.Single((await GetHostAsync(host.Id)).TrustedKeys);
        Assert.Equal(ServiceProtocol.Rdp, key.Protocol);
        Assert.Equal(rdp.CertificateFingerprint, key.Fingerprint);

        // Trusted now: straight to the desktop.
        await using var second = await StartAsync(host);
        await second.ExpectAsync("status", Ct);
        await second.ExpectAsync("connected", Ct);
        await second.WaitForInstructionAsync("img", Ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingTheTab_OrLosingTheBrowser_ClosesTheRdpConnection(bool abort)
    {
        var host = await CreateHostAsync(security: "Tls");
        await using (var trust = await StartAsync(host))
        {
            await trust.ExpectAsync("status", Ct);
            await trust.ExpectAsync("hostKey", Ct);
            await trust.SendJsonAsync(new { type = "hostKeyDecision", trust = true }, Ct);
            await trust.ExpectAsync("connected", Ct);
        }

        var before = await ContainerConnections.WaitForAsync(rdp.OpenRdpConnectionsAsync, 0, Ct);
        var session = await StartAsync(host);
        await session.ExpectAsync("status", Ct);
        await session.ExpectAsync("connected", Ct);
        await session.WaitForInstructionAsync("img", Ct);
        Assert.True(await rdp.OpenRdpConnectionsAsync() > before);

        if (abort)
        {
            session.Abort();
        }

        await session.DisposeAsync();
        Assert.Equal(before, await ContainerConnections.WaitForAsync(rdp.OpenRdpConnectionsAsync, before, Ct));
    }

    [Fact]
    public async Task UploadedFile_IsReadableInTheDesktop_AndDeletedWithTheSession()
    {
        var host = await CreateHostAsync(security: "Tls", new { username = RdpServerFixture.DriveUserName, password = RdpServerFixture.Password });
        var session = await StartAsync(host);
        await session.ExpectAsync("status", Ct);
        await session.ExpectAsync("hostKey", Ct);
        await session.SendJsonAsync(new { type = "hostKeyDecision", trust = true }, Ct);
        var uploadId = (await session.ExpectAsync("connected", Ct)).GetProperty("uploadId").GetString()!;
        await session.WaitForInstructionAsync("img", Ct);

        using var uploaded = await UploadAsync(uploadId, "hello.txt", "from the browser");
        Assert.Equal(HttpStatusCode.OK, uploaded.StatusCode);
        var body = await uploaded.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("hello.txt", body.GetProperty("name").GetString());
        Assert.Equal(@"\\tsclient\NKeeper", body.GetProperty("folder").GetString());

        // Through RDP: guacd's drive, as the signed-in user sees it. xrdp shows its short (DOS) name; Windows shows "NKeeper".
        const string Drive = "~/thinclient_drives/GUACFS";
        var read = await rdp.RunAsDriveUserAsync($"cat {Drive}/hello.txt");
        for (var attempt = 0; read.ExitCode != 0 && attempt < 40; attempt++)
        {
            await Task.Delay(500, Ct);
            read = await rdp.RunAsDriveUserAsync($"cat {Drive}/hello.txt");
        }

        Assert.Equal((0, "from the browser"), read);

        // Nothing comes back: the remote computer can't put files on it.
        await rdp.RunAsDriveUserAsync($"echo no > {Drive}/written.txt");
        Assert.Equal("hello.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(DriveDirectory, "*", SearchOption.AllDirectories))));

        var audit = await _client.GetFromJsonAsync<JsonElement>("/api/audit/events?category=files", Ct);
        Assert.Contains("rdp.upload", audit.GetRawText(), StringComparison.Ordinal);

        await session.DisposeAsync();
        for (var attempt = 0; Directory.EnumerateFileSystemEntries(DriveDirectory).Any() && attempt < 40; attempt++)
        {
            await Task.Delay(250, Ct);
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(DriveDirectory));
        using var late = await UploadAsync(uploadId, "late.txt", "x");
        Assert.Equal(HttpStatusCode.NotFound, late.StatusCode);
    }

    private async Task<HttpResponseMessage> UploadAsync(string uploadId, string name, string content)
    {
        using var form = new MultipartFormDataContent { { new StringContent(content), "file", name } };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/rdp/files/{uploadId}") { Content = form };
        request.Headers.Add(AuthClientExtensions.AntiforgeryHeader, await _client.GetAntiforgeryTokenAsync(Ct));
        return await _client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task RejectingTheCertificate_EndsTheSessionAndTrustsNothing()
    {
        var host = await CreateHostAsync(security: "Tls");

        await using var session = await StartAsync(host);
        await session.ExpectAsync("status", Ct);
        await session.ExpectAsync("hostKey", Ct);
        await session.SendJsonAsync(new { type = "hostKeyDecision", trust = false }, Ct);

        Assert.Equal(SessionErrorCodes.HostKeyRejected, (await session.ExpectAsync("error", Ct)).GetProperty("code").GetString());
        Assert.Empty((await GetHostAsync(host.Id)).TrustedKeys);
    }

    [Fact]
    public async Task ChangedCertificate_IsRefusedBeforeReachingGuacd()
    {
        var host = await CreateHostAsync(security: "Tls");
        await TrustCertificateAsync(host);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<NKeeperDbContext>().HostTrustedKeys
                .ExecuteUpdateAsync(k => k.SetProperty(x => x.Fingerprint, string.Join(':', Enumerable.Repeat("AB", 32))), Ct);
        }

        await using var session = await StartAsync(host);
        await session.ExpectAsync("status", Ct);
        var prompt = await session.ExpectAsync("hostKey", Ct);
        var error = await session.ExpectAsync("error", Ct);

        Assert.Equal("changed", prompt.GetProperty("status").GetString());
        Assert.Equal(SessionErrorCodes.HostKeyChanged, error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task RequiringNla_OnAServerWithoutIt_ExplainsTheSetting()
    {
        var host = await CreateHostAsync(security: "Nla");

        await using var session = await StartAsync(host);
        await session.ExpectAsync("status", Ct);
        var error = await session.ExpectAsync("error", Ct);

        Assert.Equal(SessionErrorCodes.SecurityNegotiationFailed, error.GetProperty("code").GetString());
        Assert.Contains("set this service's security to TLS", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AutomaticSecurity_FallsBackToTls()
    {
        var host = await CreateHostAsync(security: null);

        await using var session = await StartAsync(host);
        await session.ExpectAsync("status", Ct);
        await session.ExpectAsync("hostKey", Ct);
        await session.SendJsonAsync(new { type = "hostKeyDecision", trust = true }, Ct);
        await session.ExpectAsync("connected", Ct);
        await session.WaitForInstructionAsync("img", Ct);
    }

    [Fact]
    public async Task UnreachableGateway_IsReportedClearly()
    {
        await using var factory = new NKeeperApiFactory(
            await postgres.CreateDatabaseAsync(Ct),
            settings: new Dictionary<string, string> { ["Guacd:Host"] = "127.0.0.1", ["Guacd:Port"] = "1" });
        var (client, cookies) = await SignedInCookies.SignInAsync(factory, Ct);
        using var _ = client;
        var host = await CreateHostAsync(security: "Tls", http: client);

        await using var session = await TerminalClient.ConnectAsync(factory, cookies, Ct, protocol: "rdp");
        await session.SendJsonAsync(Start(host), Ct);
        await session.ExpectAsync("status", Ct);
        await session.ExpectAsync("hostKey", Ct);
        await session.SendJsonAsync(new { type = "hostKeyDecision", trust = true }, Ct);

        Assert.Equal(SessionErrorCodes.GatewayUnavailable, (await session.ExpectAsync("error", Ct)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task KeyOnlyCredential_IsRejected()
    {
        var host = await CreateHostAsync(security: "Tls", credential: new { username = "rdpuser", privateKey = "-----BEGIN OPENSSH PRIVATE KEY-----" });

        await using var session = await StartAsync(host);

        Assert.Equal(SessionErrorCodes.MissingSecret, (await session.ExpectAsync("error", Ct)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task SshService_CannotBeOpenedAsRdp()
    {
        var host = await CreateHostAsync(security: null, protocol: "Ssh");

        await using var session = await StartAsync(host);

        Assert.Equal(SessionErrorCodes.WrongService, (await session.ExpectAsync("error", Ct)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task SecuritySetting_RoundTripsAndOnlyAppliesToRdp()
    {
        var response = await _client.SendJsonAsync(HttpMethod.Post, "/api/hosts", new
        {
            name = "mixed",
            ipAddress = "10.0.0.5",
            services = new object[]
            {
                new { protocol = "Rdp", rdpSecurity = "Tls" },
                new { protocol = "Rdp" },
                new { protocol = "Ssh", rdpSecurity = "Nla" },
            },
        }, Ct);
        var host = (await response.Content.ReadFromJsonAsync<HostResponse>(Json, Ct))!;

        Assert.Equal([RdpSecurityMode.Tls, RdpSecurityMode.Auto, null], host.Services.Select(s => s.RdpSecurity));
    }

    private async Task<HostResponse> CreateHostAsync(string? security, object? credential = null, string protocol = "Rdp", HttpClient? http = null)
    {
        var response = await (http ?? _client).SendJsonAsync(HttpMethod.Post, "/api/hosts", new
        {
            name = $"rdp-{Guid.NewGuid():N}",
            ipAddress = RdpServerFixture.Address,
            services = new[] { new { protocol, port = (int?)rdp.Port, rdpSecurity = security } },
            credentials = new[] { credential ?? new { username = RdpServerFixture.UserName, password = RdpServerFixture.Password } },
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<HostResponse>(Json, Ct))!;
    }

    private async Task<HostResponse> GetHostAsync(Guid id) =>
        (await _client.GetFromJsonAsync<HostResponse>($"/api/hosts/{id}", Json, Ct))!;

    private static object Start(HostResponse host) => new
    {
        type = "start",
        hostId = host.Id,
        serviceIndex = 0,
        credentialId = host.Credentials[0].Id,
        width = 1024,
        height = 768,
        dpi = 96,
        audio = new[] { "audio/L16;rate=44100,channels=2" },
        image = new[] { "image/png", "image/jpeg" },
        timezone = "Europe/Berlin",
    };

    private async Task<TerminalClient> StartAsync(HostResponse host)
    {
        var session = await TerminalClient.ConnectAsync(_factory, _cookies, Ct, protocol: "rdp");
        await session.SendJsonAsync(Start(host), Ct);
        return session;
    }

    private async Task TrustCertificateAsync(HostResponse host)
    {
        await using var session = await StartAsync(host);
        await session.ExpectAsync("status", Ct);
        await session.ExpectAsync("hostKey", Ct);
        await session.SendJsonAsync(new { type = "hostKeyDecision", trust = true }, Ct);
        await session.ExpectAsync("connected", Ct);
    }
}
