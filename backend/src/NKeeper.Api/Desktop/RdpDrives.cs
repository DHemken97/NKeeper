using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using NKeeper.Api.Configuration;
using NKeeper.Api.RemoteSessions;

namespace NKeeper.Api.Desktop;

/// <summary>
/// The temporary drives of RDP sessions, which hold the files their users upload. Each session gets a
/// folder of its own under <see cref="GuacdSettings.DriveDirectory"/>, which guacd presents to the
/// remote computer as a drive (\\tsclient\NKeeper). guacd can only read it, so nothing comes back.
/// A folder is deleted when its session ends, and any left by a crash when the API starts.
/// </summary>
internal sealed partial class RdpDrives(IOptions<GuacdSettings> guacd, IHostEnvironment environment, ILogger<RdpDrives> logger) : IHostedService
{
    /// <summary>The drive's name on the remote computer.</summary>
    public const string Name = "NKeeper";

    private readonly ConcurrentDictionary<string, RdpDrive> _drives = new(StringComparer.Ordinal);

    private string? Root => string.IsNullOrWhiteSpace(guacd.Value.DriveDirectory)
        ? null
        : Path.GetFullPath(guacd.Value.DriveDirectory, environment.ContentRootPath);

    /// <summary>A drive for a new session, or null when uploads aren't set up here (the session works without).</summary>
    public RdpDrive? Open(Guid userId, Guid hostId)
    {
        if (Root is not { } root)
        {
            return null;
        }

        var id = RandomNumberGenerator.GetHexString(32, lowercase: true);
        var folder = Path.Combine(root, id);
        try
        {
            Directory.CreateDirectory(folder);
            RdpDrive.LetGuacdRead(folder, directory: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "RDP uploads are off for this session: couldn't create a folder in {Directory}", root);
            return null;
        }

        var guacdRoot = string.IsNullOrWhiteSpace(guacd.Value.DrivePath) ? root : guacd.Value.DrivePath.TrimEnd('/');
        var drive = new RdpDrive(id, userId, hostId, folder, $"{guacdRoot}/{id}", () => _drives.TryRemove(id, out _), logger);
        _drives[id] = drive;
        return drive;
    }

    /// <summary>The drive of one of the user's own open sessions.</summary>
    public RdpDrive? Find(string id, Guid userId) =>
        _drives.TryGetValue(id, out var drive) && drive.UserId == userId ? drive : null;

    /// <summary>No session is open yet, so every drive still here was left by an API that didn't stop cleanly.</summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Root is not { } root)
        {
            return Task.CompletedTask;
        }

        try
        {
            Directory.CreateDirectory(root);
            foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos().Where(e => DriveEntry().IsMatch(e.Name)))
            {
                logger.LogInformation("Deleting the leftover RDP drive {Name}", entry.Name);
                if (entry is DirectoryInfo directory)
                {
                    directory.Delete(recursive: true);
                }
                else
                {
                    entry.Delete();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Couldn't prepare the folder for RDP uploads, {Directory}", root);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(_drives.Values.Select(drive => drive.DisposeAsync().AsTask()));

    /// <summary>Only what <see cref="RdpDrive"/> creates: a mistaken setting never deletes anything else.</summary>
    [GeneratedRegex(@"^[0-9a-f]{32}(\.part)?$")]
    private static partial Regex DriveEntry();
}

/// <summary>One RDP session's drive. Disposing it deletes the files.</summary>
internal sealed partial class RdpDrive(string id, Guid userId, Guid hostId, string folder, string guacdPath, Action closed, ILogger logger) : IAsyncDisposable
{
    public const long MaxFileBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>All of a session's files together, so one session can't fill the server's disk.</summary>
    public const long MaxTotalBytes = 2 * MaxFileBytes;

    private const int DeleteAttempts = 5;

    /// <summary>One upload at a time; closing waits for the current one to stop.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private long _used;
    private bool _deleted;

    public string Id { get; } = id;
    public Guid UserId { get; } = userId;
    public Guid HostId { get; } = hostId;

    /// <summary>The folder as guacd sees it.</summary>
    public string GuacdPath { get; } = guacdPath;

    /// <summary>
    /// Puts a file on the drive and returns the name it got: a second "a.txt" becomes "a (2).txt", as the
    /// first may be open on the remote computer. The file appears only once it's complete.
    /// </summary>
    public async Task<string> SaveAsync(string fileName, Stream content, long length, CancellationToken cancellationToken)
    {
        var name = SafeName(fileName) ?? throw new SessionException(SessionErrorCodes.FileOperationFailed, $"“{fileName}” isn't a valid file name.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
        var part = folder + ".part";
        try
        {
            await _gate.WaitAsync(stop.Token);
            try
            {
                stop.Token.ThrowIfCancellationRequested();
                if (length > MaxFileBytes || _used + length > MaxTotalBytes)
                {
                    throw new SessionException(
                        SessionErrorCodes.FileOperationFailed,
                        $"“{name}” is too big: a file can have up to 2 GB, and a session's files 4 GB together. Reconnecting empties the drive.");
                }

                try
                {
                    await using (var target = File.Create(part))
                    {
                        await content.CopyToAsync(target, stop.Token);
                    }

                    LetGuacdRead(part, directory: false);
                    name = Unused(name);
                    File.Move(part, Path.Combine(folder, name));
                    _used += length;
                    return name;
                }
                catch
                {
                    File.Delete(part);
                    throw;
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SessionException(SessionErrorCodes.SessionNotFound, "The Remote Desktop session ended before the upload finished.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Couldn't store an upload for the RDP session to host {HostId}", HostId);
            throw new SessionException(SessionErrorCodes.FileOperationFailed, $"The NKeeper server couldn't store “{name}”. Its disk may be full.", ex);
        }
    }

    /// <summary>Stops an upload in progress and deletes the drive's files. Never throws, and can be called again.</summary>
    public async ValueTask DisposeAsync()
    {
        closed();
        await _closing.CancelAsync();
        await _gate.WaitAsync();
        try
        {
            for (var attempt = 1; !_deleted; attempt++)
            {
                try
                {
                    Directory.Delete(folder, recursive: true);
                    _deleted = true;
                }
                catch (DirectoryNotFoundException)
                {
                    _deleted = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // On Windows a file guacd is just closing can't be deleted yet.
                    if (attempt == DeleteAttempts)
                    {
                        logger.LogError(ex, "Couldn't delete the RDP drive {Folder}; it's deleted when the API next starts", folder);
                        return;
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt));
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>guacd runs as another account: it may read, whatever the API's umask is, but not write.</summary>
    internal static void LetGuacdRead(string path, bool directory)
    {
        if (!OperatingSystem.IsWindows())
        {
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            File.SetUnixFileMode(path, directory ? mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute : mode);
        }
    }

    /// <summary>The file's own name as Windows accepts it (a crafted name can't climb out of the folder), or null.</summary>
    internal static string? SafeName(string fileName)
    {
        var name = NotInWindowsNames().Replace(fileName[(fileName.LastIndexOfAny(['/', '\\']) + 1)..], "_").TrimEnd('.', ' ');
        // Room for " (2)" within the 255 bytes Linux allows.
        if (string.IsNullOrWhiteSpace(name) || Encoding.UTF8.GetByteCount(name) > 240)
        {
            return null;
        }

        return DeviceName().IsMatch(name) ? "_" + name : name;
    }

    private string Unused(string name)
    {
        var candidate = name;
        for (var number = 2; Path.Exists(Path.Combine(folder, candidate)); number++)
        {
            candidate = $"{Path.GetFileNameWithoutExtension(name)} ({number}){Path.GetExtension(name)}";
        }

        return candidate;
    }

    [GeneratedRegex(@"[<>:""|?*\x00-\x1f]")]
    private static partial Regex NotInWindowsNames();

    [GeneratedRegex(@"^(con|prn|aux|nul|com\d|lpt\d)\s*(\.|$)", RegexOptions.IgnoreCase)]
    private static partial Regex DeviceName();
}
