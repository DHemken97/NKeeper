using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using NKeeper.Api.Access;
using NKeeper.Api.Auditing;
using NKeeper.Api.RemoteSessions;
using NKeeper.Api.Ssh;
using NKeeper.Infrastructure.Inventory;
using Renci.SshNet;

namespace NKeeper.Api.Connections;

/// <summary>The first message: which host and login, and how often to refresh (0: only when asked).</summary>
public sealed record ConnectionMonitorStartMessage : SessionStartMessage
{
    [Range(0, 300)]
    public int? IntervalSeconds { get; init; }
}

/// <summary>
/// The connection monitor (Connect ▸ Tools ▸ Connection Monitor): a Linux host's open connections,
/// read with <c>ss</c> over one SSH connection every few seconds while the tab is open, as
/// <c>{ type: "snapshot", … }</c>. The browser sends <c>interval</c> (seconds, 0 to pause), <c>refresh</c>
/// and <c>close</c> (a connection's ID, for those who may manage the host). Closing the tab drops the
/// SSH connection; nothing is left running on the host.
/// </summary>
internal sealed class ConnectionMonitorSession(
    SessionTargetResolver resolver, TrustedKeyStore trustedKeys, HostAccess access, AuditLog audit, TimeProvider time, ILogger<ConnectionMonitorSession> logger)
{
    private const int DefaultSshPort = 22;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);

    private sealed record ClientMessage(string? Type, int? Seconds, string? Id);

    public async Task RunAsync(SessionSocket socket, RequestUser user, CancellationToken cancellationToken)
    {
        try
        {
            var start = await socket.ReceiveStartAsync<ConnectionMonitorStartMessage>(cancellationToken);
            var target = await resolver.ResolveAsync(start, user, ServiceProtocol.Ssh, DefaultSshPort, cancellationToken);
            await socket.SendJsonAsync(new { type = "status", status = "connecting", target = target.Display }, cancellationToken);
            using var client = await ConnectAsync(socket, target, user, cancellationToken);
            var canManage = await access.GetPermissionAsync(start.HostId, user, cancellationToken) == HostPermission.Manage;
            await socket.SendJsonAsync(new { type = "connected", target = target.Display }, cancellationToken);
            await audit.RecordAsync(new AuditEntry("connections.monitor", start.HostId, $"as {target.Username}"));

            var interval = start.IntervalSeconds ?? ConnectionMonitor.DefaultIntervalSeconds;
            await MonitorAsync(socket, client, start.HostId, canManage, interval, cancellationToken);
        }
        catch (SessionException ex)
        {
            await socket.SendErrorAndCloseAsync(ex.Code, ex.Message, cancellationToken);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
            // The browser went away (the tab closed).
        }
        catch (Exception ex) when (ex is IOException or SocketException or Renci.SshNet.Common.SshException)
        {
            logger.LogInformation(ex, "Connection monitor for user {UserId} ended", user.Id);
            await socket.SendErrorAndCloseAsync(SessionErrorCodes.ConnectionFailed, "The connection to the host was lost.", cancellationToken);
        }
    }

    /// <summary>Connects, asking the user to trust the host key the first time (as a terminal would).</summary>
    private async Task<SshClient> ConnectAsync(SessionSocket socket, SessionTarget target, RequestUser user, CancellationToken cancellationToken)
    {
        try
        {
            return await SshCommandConnection.ConnectAsync(target, null, user.Id, trustedKeys, cancellationToken);
        }
        catch (HostKeyTrustRequiredException trust)
        {
            var trusted = await socket.AskToTrustAsync(
                new { type = "hostKey", status = "unknown", kind = "ssh", port = target.Port, algorithm = trust.Algorithm, fingerprint = trust.Fingerprint },
                cancellationToken);
            if (!trusted)
            {
                throw new SessionException(SessionErrorCodes.HostKeyRejected, "The host key was not trusted, so NKeeper didn't connect.");
            }

            return await SshCommandConnection.ConnectAsync(target, trust.Fingerprint, user.Id, trustedKeys, cancellationToken);
        }
    }

    private async Task MonitorAsync(SessionSocket socket, SshClient client, Guid hostId, bool canManage, int interval, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var wake = new SemaphoreSlim(0);
        var closes = new ConcurrentQueue<string>();
        var seconds = Clamp(interval);
        var browser = ReceiveAsync(socket, wake, closes, s => seconds = Clamp(s), stop.Token);

        var startedAt = time.GetUtcNow();
        var firstSeen = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        IReadOnlyDictionary<int, string> users = new Dictionary<int, string>();
        var shown = new Dictionary<string, MonitoredConnection>(StringComparer.Ordinal);
        var first = true;
        try
        {
            while (!browser.IsCompleted)
            {
                while (closes.TryDequeue(out var id))
                {
                    await CloseAsync(socket, client, hostId, canManage, shown.GetValueOrDefault(id), id, stop.Token);
                }

                var reading = ConnectionMonitor.ParseReading(await RunAsync(client, ConnectionMonitor.Script(withUsers: first), stop.Token));
                users = reading.Users ?? users;
                var now = first ? startedAt : time.GetUtcNow();
                var connections = ConnectionMonitor.Connections(reading, users, firstSeen, startedAt, now);
                shown = connections.ToDictionary(c => c.Id, StringComparer.Ordinal);
                first = false;
                await socket.SendJsonAsync(
                    new
                    {
                        type = "snapshot",
                        atUtc = now,
                        connections,
                        listening = reading.Sockets.Count(s => s.Listening),
                        root = reading.Root,
                        canClose = canManage && reading.Root,
                        problem = reading.Problem,
                    },
                    stop.Token);

                // Until the next refresh, or sooner when the browser asks (refresh, close, a new interval).
                var waitFor = seconds == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(seconds);
                await Task.WhenAny(browser, wake.WaitAsync(waitFor, stop.Token));
            }
        }
        catch (OperationCanceledException) when (browser.IsCompleted)
        {
            // Stopped by the browser while reading.
        }

        // The tab closed: dropping the connection ends anything still running on the host.
        await stop.CancelAsync();
        client.Disconnect();
        await socket.AcknowledgeCloseAsync();
        await browser.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    private static int Clamp(int seconds) => seconds <= 0 ? 0 : Math.Clamp(seconds, ConnectionMonitor.MinIntervalSeconds, 300);

    /// <summary>Reads the browser's messages until it closes; each wakes the monitor.</summary>
    private static async Task ReceiveAsync(SessionSocket socket, SemaphoreSlim wake, ConcurrentQueue<string> closes, Action<int> setInterval, CancellationToken cancellationToken)
    {
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var (type, data) = await socket.ReceiveAsync(cancellationToken);
                if (type == WebSocketMessageType.Close)
                {
                    return;
                }

                ClientMessage? message;
                try
                {
                    message = type == WebSocketMessageType.Text ? JsonSerializer.Deserialize<ClientMessage>(data, SessionJson.Options) : null;
                }
                catch (JsonException)
                {
                    continue;
                }

                switch (message?.Type)
                {
                    case "interval" when message.Seconds is { } seconds:
                        setInterval(seconds);
                        break;
                    case "close" when message.Id is { Length: > 0 and <= 200 } id:
                        closes.Enqueue(id);
                        break;
                    case "refresh":
                        break;
                    default:
                        continue;
                }

                wake.Release();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
            // Closed.
        }
    }

    /// <summary>Closes one connection the browser chose from the last reading, for those who may manage the host.</summary>
    private async Task CloseAsync(SessionSocket socket, SshClient client, Guid hostId, bool canManage, MonitoredConnection? connection, string id, CancellationToken cancellationToken)
    {
        (bool Closed, string Message) result;
        if (!canManage)
        {
            result = (false, "Only those who may manage this host can close its connections.");
        }
        else if (connection is null)
        {
            result = (false, "That connection isn't open any more.");
        }
        else if (!ConnectionMonitor.CanClose(connection))
        {
            result = (false, "Only open TCP connections can be closed.");
        }
        else
        {
            result = ConnectionMonitor.ParseClose(await RunAsync(client, ConnectionMonitor.CloseScript(connection), cancellationToken), connection);
            if (result.Closed)
            {
                var programs = string.Join(", ", connection.Processes.Select(p => $"{p.Name} ({p.Pid})"));
                await audit.RecordAsync(new AuditEntry(
                    "connections.close",
                    hostId,
                    $"{connection.LocalAddress}:{connection.LocalPort} ↔ {connection.RemoteAddress}:{connection.RemotePort}{(programs.Length > 0 ? $" · {programs}" : string.Empty)}"));
            }
        }

        await socket.SendJsonAsync(new { type = "closeResult", id, ok = result.Closed, message = result.Message }, cancellationToken);
    }

    private static async Task<string> RunAsync(SshClient client, string script, CancellationToken cancellationToken)
    {
        using var command = await HostCommand.CreateAsync(client, script, cancellationToken);
        command.CommandTimeout = CommandTimeout;
        try
        {
            await command.ExecuteAsync(cancellationToken);
        }
        catch (Renci.SshNet.Common.SshOperationTimeoutException)
        {
            throw new SessionException(SessionErrorCodes.Timeout, "ss didn't answer in time.");
        }

        return command.Result;
    }
}
