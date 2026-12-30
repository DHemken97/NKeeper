using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Routing;
using NKeeper.Api.Controllers;

namespace NKeeper.Api.Tests;

/// <summary>
/// The bundled nginx passes WebSocket upgrades only for the paths its remote-session location matches;
/// any other path loses the upgrade, and the browser sees the socket close at once while the rest of
/// NKeeper works. Every WebSocket endpoint the API has must be matched.
/// </summary>
public sealed class NginxWebSocketTests
{
    private const string Snippet = "frontend/nginx/snippets/app-locations.conf";

    [Fact]
    public void Every_WebSocket_endpoint_gets_the_upgrade()
    {
        var conf = FindRepoFile(Snippet);
        if (conf is null)
        {
            Assert.Skip($"{Snippet} isn't next to these tests (they're running outside the repository).");
        }

        var location = Regex.Match(File.ReadAllText(conf), @"location ~ (\^/api/\([a-z|]+\)/) \{");
        Assert.True(location.Success, "The WebSocket location wasn't found in the nginx snippet.");
        var upgraded = new Regex(location.Groups[1].Value);

        // RemoteSessionsController's endpoints, and the console channels (SPICE, VNC) KvmController opens.
        var endpoints = Routes(typeof(RemoteSessionsController))
            .Concat(Routes(typeof(KvmController)).Where(r => r.Contains("/channel/", StringComparison.Ordinal)))
            .ToList();
        Assert.Contains("/api/connections/monitor", endpoints);
        Assert.All(endpoints, path => Assert.True(upgraded.IsMatch(path), $"{path} isn't in the nginx WebSocket location ({location.Groups[1].Value})."));
    }

    private static IEnumerable<string> Routes(Type controller) =>
        controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>())
            .Where(a => a.HttpMethods.Contains("GET") && a.Template is not null)
            .Select(a => "/" + Regex.Replace(a.Template!, @"\{[^}]+\}", "x"));

    private static string? FindRepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, relative);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }
}
