using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NKeeper.Api.Contracts.Inventory;
using NKeeper.Api.Inventory;
using NKeeper.Api.Tests.Infrastructure;
using NKeeper.Infrastructure.Persistence;

namespace NKeeper.Api.Tests;

/// <summary>Recording the connections scans find, listing them for the dependency map, and forgetting a host's.</summary>
public sealed class ConnectionStoreTests(PostgresServerFixture postgres) : IAsyncLifetime
{
    private NKeeperApiFactory _factory = null!;
    private HttpClient _admin = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = new NKeeperApiFactory(await postgres.CreateDatabaseAsync(Ct));
        _admin = await _factory.CreateSignedInClientAsync(Ct);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Connections_AreAddedThenUpdated_ListedAndForgotten()
    {
        var app = await CreateHostAsync("app01", "10.1.1.5");
        var db = new ScannedConnection(null, "10.1.2.9", 5432, "tcp", "capture", "PostgreSQL");
        var dns = new ScannedConnection(null, "10.1.1.53", 53, "udp", "capture", "DNS");
        var first = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        Assert.Equal(2, await RecordAsync([(app, db), (app, dns)], first));
        Assert.Equal(1, await RecordAsync([(app, db), (app, db)], first.AddDays(1)));

        var listed = await _admin.GetFromJsonAsync<List<JsonElement>>("/api/connections", Ct);
        var postgresRow = listed!.Single(c => c.GetProperty("port").GetInt32() == 5432);
        Assert.Equal(app, postgresRow.GetProperty("hostId").GetGuid());
        Assert.Equal("PostgreSQL", postgresRow.GetProperty("service").GetString());
        Assert.Equal(2, postgresRow.GetProperty("timesSeen").GetInt32());
        Assert.Equal(first, postgresRow.GetProperty("firstSeenUtc").GetDateTimeOffset());
        Assert.Equal(first.AddDays(1), postgresRow.GetProperty("lastSeenUtc").GetDateTimeOffset());
        Assert.Equal("udp", listed!.Single(c => c.GetProperty("port").GetInt32() == 53).GetProperty("transport").GetString());

        var forget = await _admin.SendJsonAsync(HttpMethod.Delete, $"/api/hosts/{app}/connections", null, Ct);
        Assert.Equal(HttpStatusCode.NoContent, forget.StatusCode);
        Assert.Empty((await _admin.GetFromJsonAsync<List<JsonElement>>("/api/connections", Ct))!);
    }

    [Fact]
    public async Task Connections_OfDeletedHosts_Go()
    {
        var app = await CreateHostAsync("app02", "10.1.1.6");
        await RecordAsync([(app, new ScannedConnection(null, "10.1.2.9", 5432, "tcp", "socket", null))], DateTimeOffset.UtcNow);

        var deleted = await _admin.SendJsonAsync(HttpMethod.Delete, $"/api/hosts/{app}", null, Ct);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Empty((await _admin.GetFromJsonAsync<List<JsonElement>>("/api/connections", Ct))!);
    }

    private async Task<int> RecordAsync(List<(Guid, ScannedConnection)> connections, DateTimeOffset now)
    {
        using var scope = _factory.Services.CreateScope();
        return await ConnectionStore.RecordAsync(scope.ServiceProvider.GetRequiredService<NKeeperDbContext>(), connections, now, Ct);
    }

    private async Task<Guid> CreateHostAsync(string name, string ip)
    {
        var response = await _admin.SendJsonAsync(HttpMethod.Post, "/api/hosts", new { name, ipAddress = ip }, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
    }
}
