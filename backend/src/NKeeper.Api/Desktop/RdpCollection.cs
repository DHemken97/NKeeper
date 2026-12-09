using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NKeeper.Api.Configuration;
using NKeeper.Api.Contracts.Inventory;
using NKeeper.Api.Inventory.Scanning;
using NKeeper.Api.RemoteSessions;
using NKeeper.Api.Ssh;
using NKeeper.Infrastructure.Inventory;

namespace NKeeper.Api.Desktop;

/// <summary>
/// The internal scan for Windows servers that only Remote Desktop reaches. NKeeper signs in through
/// guacd with no browser attached and gives the session a drive of its own (\\tsclient\NKeeper).
/// It uploads <c>rdp_collect.ps1</c> to that drive over the Guacamole protocol, opens the Run box
/// (Win+R) and types the command that starts it. The script reads the server's own state, writes
/// its results into the drive's Download folder (which guacd hands to NKeeper and deletes),
/// deletes itself and signs out. Nothing is installed on the server, and nothing is shared between
/// guacd's and the API's file systems: both files travel over the guacd connection.
/// </summary>
internal sealed class RdpCollection(IOptions<GuacdSettings> guacd, TrustedKeyStore trustedKeys, ILogger<RdpCollection> logger)
{
    private const string DriveName = "NKeeper";

    /// <summary>A folder in guacd's own file system (its container's /tmp); each run's files have its id.</summary>
    private const string DrivePath = "/tmp/nkeeper-collection";

    private const int BlobBytes = 6 * 1024;
    private const int KeySuperLeft = 0xFFEB;
    private const int KeyControlLeft = 0xFFE3;
    private const int KeyReturn = 0xFF0D;
    private const int KeyEscape = 0xFF1B;

    private static readonly TimeSpan Overall = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DriveWait = TimeSpan.FromSeconds(60);

    /// <summary>How long the screen must stay still before the desktop counts as ready to type into.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(4);

    /// <summary>Signing in draws for a while (welcome screen, then the desktop): don't type before this.</summary>
    private static readonly TimeSpan MinimumSignIn = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan MaximumSignIn = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan StartWait = TimeSpan.FromSeconds(30);
    private const int Attempts = 4;
    private static readonly TimeSpan ResultWait = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan SignOutWait = TimeSpan.FromSeconds(20);

    /// <summary>Instructions that don't change the screen, so they don't keep the desktop from counting as still.</summary>
    private static readonly HashSet<string> NotDrawing = ["sync", "nop", "ack", "file", "end", "filesystem", "name", "msg", "required", "error", "disconnect", "args", "body", "undefine"];

    /// <summary>
    /// The server's TLS certificate, trusted on first use exactly like RDP sessions: a known one must
    /// match, and an unknown one is trusted only when it is <paramref name="trustFingerprint"/>
    /// (otherwise <see cref="HostKeyTrustRequiredException"/> asks the user to confirm it).
    /// </summary>
    public async Task<RdpServerIdentity> VerifyCertificateAsync(SessionTarget target, string? trustFingerprint, Guid userId, CancellationToken cancellationToken)
    {
        var identity = await RdpCertificateProbe.ProbeAsync(target.Address, target.Port, target.Service.RdpSecurity ?? RdpSecurityMode.Auto, cancellationToken);
        var known = target.KnownKeys.FirstOrDefault(k => k.Algorithm == DesktopSession.CertificateAlgorithm);
        if (known is not null)
        {
            if (string.Equals(known.Fingerprint, identity.Fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                return identity;
            }

            trustedKeys.LogChanged(target, ServiceProtocol.Rdp, known.Fingerprint, identity.Fingerprint);
            throw new SessionException(SessionErrorCodes.HostKeyChanged, TrustedKeyStore.ChangedMessage("TLS certificate", target));
        }

        if (!string.Equals(trustFingerprint, identity.Fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new HostKeyTrustRequiredException(CertificateLabel, identity.Fingerprint);
        }

        await trustedKeys.TrustAsync(target, ServiceProtocol.Rdp, DesktopSession.CertificateAlgorithm, identity.Fingerprint, userId);
        return identity;
    }

    /// <summary>The "algorithm" a scan's trust prompt shows for an RDP server's certificate.</summary>
    public const string CertificateLabel = "TLS certificate";

    public async Task<ScanFindings> RunAsync(SessionTarget target, RdpServerIdentity identity, CancellationToken cancellationToken)
    {
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overall.CancelAfter(Overall);
        var token = overall.Token;
        var id = RandomNumberGenerator.GetHexString(12, lowercase: true);
        var run = new Run(id);
        var clock = Stopwatch.StartNew();

        await using var connection = await GuacdConnection.OpenAsync(guacd.Value.Host, guacd.Value.Port, token);
        await connection.HandshakeAsync("rdp", new GuacdClientInfo(1280, 800, 96, [], ["image/png"], null), Values(target, identity), token);
        logger.LogInformation("RDP collection {RunId} signing in to host {HostId} ({Address}:{Port})", id, target.HostId, target.Address, target.Port);

        var reader = ReadAsync(connection, run, clock, token);
        var keepAlive = KeepAliveAsync(connection, token);
        try
        {
            await Until(run.DriveReady.Task, reader, DriveWait, "The server didn't accept NKeeper's drive in time.", token);
            await UploadAsync(connection, run, $"collect-{id}.ps1", Encoding.UTF8.GetBytes(Script(id)), reader, token);

            await WaitForDesktopAsync(run, clock, reader, token);
            for (var attempt = 1; !run.Started.Task.IsCompleted; attempt++)
            {
                if (attempt > Attempts)
                {
                    throw new SessionException(
                        SessionErrorCodes.ConnectionFailed,
                        "NKeeper signed in but the collection script never started. The server must allow drive redirection (\\\\tsclient), " +
                        "use a US keyboard layout, and let the account open the Run box (Win+R) and PowerShell.");
                }

                logger.LogInformation("RDP collection {RunId}: starting the script (attempt {Attempt})", id, attempt);
                await TypeCommandAsync(connection, id, token);
                await Task.WhenAny(run.Started.Task, reader, Task.Delay(StartWait, token));
                Fail(reader, token);
            }

            var json = await Until(run.Results.Task, reader, ResultWait, "The collection script started but didn't finish in time.", token);
            var findings = Parse(target.Address, json);

            // The script signs out a few seconds after handing over its results; guacd then closes.
            await Task.WhenAny(reader, Task.Delay(SignOutWait, token));
            logger.LogInformation("RDP collection {RunId} for host {HostId} finished after {Duration}", id, target.HostId, clock.Elapsed);
            return findings;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SessionException(SessionErrorCodes.Timeout, "The collection over Remote Desktop didn't finish in time.");
        }
        finally
        {
            await connection.DisposeAsync();
            await Task.WhenAll(reader, keepAlive).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }

    /// <summary>The results document, or the script's own error.</summary>
    internal static ScanFindings Parse(string reachedAt, string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new SessionException(SessionErrorCodes.ConnectionFailed, "The collection script's results couldn't be read.");
            }

            if (root.TryGetProperty("error", out var error) && error.GetString() is { Length: > 0 } message)
            {
                throw new SessionException(SessionErrorCodes.ConnectionFailed, message);
            }

            var findings = ImpacketWmiScan.Parse(reachedAt, root);
            return findings with { Notes = [.. findings.Notes, "Collected over Remote Desktop: NKeeper signed in, ran a read-only script and signed out."] };
        }
        catch (JsonException)
        {
            throw new SessionException(SessionErrorCodes.ConnectionFailed, "The collection script's results couldn't be read.");
        }
    }

    /// <summary>The script with this run's id.</summary>
    internal static string Script(string id) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Inventory", "Scanning", "rdp_collect.ps1")).Replace("__ID__", id, StringComparison.Ordinal);

    /// <summary>What is typed into the Run box (it takes up to 259 characters).</summary>
    internal static string Command(string id) =>
        $"powershell -NoProfile -NonInteractive -WindowStyle Hidden -Command \"iex ([IO.File]::ReadAllText('\\\\tsclient\\{DriveName}\\collect-{id}.ps1'))\"";

    /// <summary>
    /// guacd's RDP parameters: the session's own drive with uploads and downloads on, and nothing
    /// else a browser session doesn't have (no printer, audio, clipboard use or recording).
    /// </summary>
    internal static Dictionary<string, string> Values(SessionTarget target, RdpServerIdentity identity) => new()
    {
        ["hostname"] = target.Address,
        ["port"] = GuacdConnection.Invariant(target.Port),
        ["username"] = target.Username,
        ["domain"] = target.Domain ?? string.Empty,
        ["password"] = target.Password!,
        ["security"] = identity.GuacdSecurity,
        ["cert-fingerprints"] = identity.PinnedFingerprint,
        ["width"] = "1280",
        ["height"] = "800",
        ["dpi"] = "96",
        ["client-name"] = "NKeeper",
        ["enable-drive"] = "true",
        ["drive-name"] = DriveName,
        ["drive-path"] = DrivePath,
        ["create-drive-path"] = "true",
        ["disable-audio"] = "true",
        ["disable-copy"] = "true",
        ["disable-paste"] = "true",
        // A plain desktop draws (and settles) sooner.
        ["enable-wallpaper"] = "false",
        ["enable-theming"] = "false",
        ["enable-desktop-composition"] = "false",
        ["enable-menu-animations"] = "false",
    };

    private sealed class Run(string id)
    {
        public string Id { get; } = id;
        public TaskCompletionSource DriveReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> Results { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Acknowledgements of NKeeper's own upload, in order.</summary>
        public System.Threading.Channels.Channel<(string Message, int Status)> UploadAcks { get; } = System.Threading.Channels.Channel.CreateUnbounded<(string, int)>();

        /// <summary>Files guacd is handing over (from the Download folder), by stream.</summary>
        public Dictionary<string, (string Name, MemoryStream Data)> Downloads { get; } = [];

        /// <summary>When the screen first and last changed (the run's clock), or null before anything was drawn.</summary>
        public TimeSpan? FirstDrawn { get; set; }

        public TimeSpan LastDrawn { get; set; }
    }

    /// <summary>guacd's side: answers its syncs, takes in the files it hands over, and notes when the screen changes.</summary>
    private async Task ReadAsync(GuacdConnection connection, Run run, Stopwatch clock, CancellationToken cancellationToken)
    {
        string? error = null;
        while (await connection.ReadInstructionAsync(cancellationToken) is { } instruction)
        {
            var args = instruction.Args;
            switch (instruction.Opcode)
            {
                case "sync" when args.Count > 0:
                    // guacd slows down for a client that doesn't keep up with its frames.
                    await connection.WriteAsync(GuacamoleInstruction.Encode("sync", args[0]), cancellationToken);
                    break;
                case "filesystem":
                    run.DriveReady.TrySetResult();
                    break;
                case "ack" when args.Count >= 3:
                    run.UploadAcks.Writer.TryWrite((args[1], int.TryParse(args[2], out var status) ? status : -1));
                    break;
                case "file" when args.Count >= 3:
                    run.Downloads[args[0]] = (args[2], new MemoryStream());
                    await Ack(args[0]);
                    break;
                case "blob" when args.Count >= 2 && run.Downloads.TryGetValue(args[0], out var download):
                    var bytes = Convert.FromBase64String(args[1]);
                    if (download.Data.Length + bytes.Length > 16 * 1024 * 1024)
                    {
                        throw new SessionException(SessionErrorCodes.ConnectionFailed, "The collection script's results were too large.");
                    }

                    download.Data.Write(bytes);
                    await Ack(args[0]);
                    break;
                case "end" when args.Count >= 1 && run.Downloads.Remove(args[0], out var done):
                    Received(run, done.Name, done.Data.ToArray());
                    break;
                case "error":
                    error = args.ElementAtOrDefault(0);
                    logger.LogInformation("RDP collection {RunId} reported: {Message} (status {Status})", run.Id, error, args.ElementAtOrDefault(1));
                    if (args.ElementAtOrDefault(1) is "769" or "771")
                    {
                        throw new SessionException(SessionErrorCodes.AuthenticationFailed, "Windows refused the login. Check the username, password and domain.");
                    }

                    break;
                case "disconnect":
                    break;
                default:
                    if (!NotDrawing.Contains(instruction.Opcode))
                    {
                        run.LastDrawn = clock.Elapsed;
                        run.FirstDrawn ??= run.LastDrawn;
                    }

                    break;
            }
        }

        if (!run.Results.Task.IsCompleted)
        {
            throw new SessionException(
                SessionErrorCodes.ConnectionFailed,
                error is null ? "The Remote Desktop connection ended before the collection finished." : $"The Remote Desktop connection ended: {error}");
        }

        Task Ack(string stream) => connection.WriteAsync(GuacamoleInstruction.Encode("ack", stream, "OK", "0"), cancellationToken);
    }

    private static void Received(Run run, string name, byte[] data)
    {
        if (name == $"started-{run.Id}.txt")
        {
            run.Started.TrySetResult();
        }
        else if (name == $"results-{run.Id}.json")
        {
            run.Started.TrySetResult();
            run.Results.TrySetResult(Encoding.UTF8.GetString(data).TrimStart('﻿'));
        }
    }

    private static async Task KeepAliveAsync(GuacdConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                await connection.WriteAsync(GuacamoleInstruction.Encode("nop"), cancellationToken);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
        }
    }

    /// <summary>Uploads a file to the drive's root, waiting for guacd to acknowledge each part.</summary>
    private static async Task UploadAsync(GuacdConnection connection, Run run, string name, byte[] content, Task reader, CancellationToken cancellationToken)
    {
        const string Stream = "0";
        await connection.WriteAsync(GuacamoleInstruction.Encode("file", Stream, "text/plain", name), cancellationToken);
        await Acknowledged();
        for (var offset = 0; offset < content.Length; offset += BlobBytes)
        {
            var part = content.AsSpan(offset, Math.Min(BlobBytes, content.Length - offset));
            await connection.WriteAsync(GuacamoleInstruction.Encode("blob", Stream, Convert.ToBase64String(part)), cancellationToken);
            await Acknowledged();
        }

        await connection.WriteAsync(GuacamoleInstruction.Encode("end", Stream), cancellationToken);

        async Task Acknowledged()
        {
            var ack = run.UploadAcks.Reader.ReadAsync(cancellationToken).AsTask();
            var (message, status) = await Until(ack, reader, TimeSpan.FromSeconds(30), "The server didn't accept the collection script in time.", cancellationToken);
            if (status != 0)
            {
                throw new SessionException(SessionErrorCodes.ConnectionFailed, $"guacd refused the collection script: {message}");
            }
        }
    }

    /// <summary>Waits for signing in to finish: something was drawn, then the screen stayed still for a while.</summary>
    private static async Task WaitForDesktopAsync(Run run, Stopwatch clock, Task reader, CancellationToken cancellationToken)
    {
        while (clock.Elapsed < MaximumSignIn)
        {
            Fail(reader, cancellationToken);
            var now = clock.Elapsed;
            if (run.FirstDrawn is { } first && now - first >= MinimumSignIn && now - run.LastDrawn >= Quiet)
            {
                return;
            }

            await Task.WhenAny(reader, Task.Delay(500, cancellationToken));
        }
    }

    /// <summary>Win+R, select what the Run box holds, type the command, Enter.</summary>
    private static async Task TypeCommandAsync(GuacdConnection connection, string id, CancellationToken cancellationToken)
    {
        await Tap(KeyEscape);
        await Task.Delay(500, cancellationToken);
        await Chord(KeySuperLeft, 'r');
        await Task.Delay(2000, cancellationToken);
        await Chord(KeyControlLeft, 'a');
        foreach (var c in Command(id))
        {
            await Tap(c);
        }

        await Task.Delay(300, cancellationToken);
        await Tap(KeyReturn);

        async Task Tap(int keysym)
        {
            await Key(keysym, true);
            await Key(keysym, false);
            await Task.Delay(15, cancellationToken);
        }

        async Task Chord(int modifier, int keysym)
        {
            await Key(modifier, true);
            await Task.Delay(50, cancellationToken);
            await Tap(keysym);
            await Key(modifier, false);
        }

        Task Key(int keysym, bool pressed) =>
            connection.WriteAsync(GuacamoleInstruction.Encode("key", GuacdConnection.Invariant(keysym), pressed ? "1" : "0"), cancellationToken);
    }

    /// <summary>Throws the reader's failure, if it has stopped.</summary>
    private static void Fail(Task reader, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (reader.IsCompleted)
        {
            reader.GetAwaiter().GetResult();
            throw new SessionException(SessionErrorCodes.ConnectionFailed, "The Remote Desktop connection ended before the collection finished.");
        }
    }

    private static async Task<T> Until<T>(Task<T> task, Task reader, TimeSpan limit, string timedOut, CancellationToken cancellationToken)
    {
        await Until((Task)task, reader, limit, timedOut, cancellationToken);
        return await task;
    }

    private static async Task Until(Task task, Task reader, TimeSpan limit, string timedOut, CancellationToken cancellationToken)
    {
        if (await Task.WhenAny(task, reader, Task.Delay(limit, cancellationToken)) == task)
        {
            await task;
            return;
        }

        Fail(reader, cancellationToken);
        throw new SessionException(SessionErrorCodes.Timeout, timedOut);
    }
}
