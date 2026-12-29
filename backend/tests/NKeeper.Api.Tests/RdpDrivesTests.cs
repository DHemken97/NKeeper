using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NKeeper.Api.Configuration;
using NKeeper.Api.Desktop;
using NKeeper.Api.RemoteSessions;

namespace NKeeper.Api.Tests;

/// <summary>The temporary drives of RDP sessions: what lands on them, who may use them, and that they go away.</summary>
public sealed class RdpDrivesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nkeeper-tests", $"drives-{Guid.NewGuid():N}");
    private readonly Guid _user = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void WithoutADirectory_SessionsHaveNoDrive() => Assert.Null(Drives(null).Open(_user, Guid.NewGuid()));

    [Fact]
    public async Task EachSession_HasItsOwnFolder_ForItsUserOnly_UntilItEnds()
    {
        var drives = Drives(_root, "/guacd/");
        var first = drives.Open(_user, Guid.NewGuid())!;
        await using var second = drives.Open(_user, Guid.NewGuid())!;
        await SaveAsync(first, "a.txt", "one");

        Assert.Equal($"/guacd/{first.Id}", first.GuacdPath);
        Assert.Same(first, drives.Find(first.Id, _user));
        Assert.Null(drives.Find(first.Id, Guid.NewGuid()));

        await first.DisposeAsync();
        await first.DisposeAsync();

        Assert.Null(drives.Find(first.Id, _user));
        Assert.Equal(second.Id, Path.GetFileName(Assert.Single(Directory.GetFileSystemEntries(_root))));
    }

    [Fact]
    public async Task ATakenName_GetsANumber()
    {
        await using var drive = Drives(_root).Open(_user, Guid.NewGuid())!;

        Assert.Equal("a.txt", await SaveAsync(drive, "a.txt", "one"));
        Assert.Equal("a (2).txt", await SaveAsync(drive, "a.txt", "two"));
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(_root, drive.Id, "a.txt"), Ct));
    }

    [Theory]
    [InlineData("../../escape.txt", "escape.txt")]
    [InlineData(@"C:\Users\me\notes.txt", "notes.txt")]
    [InlineData("what? a:b.txt", "what_ a_b.txt")]
    [InlineData("trailing. ", "trailing")]
    [InlineData("con.txt", "_con.txt")]
    [InlineData("console.txt", "console.txt")]
    [InlineData("..", null)]
    [InlineData("folder/", null)]
    public void Names_AreMadeSafeForWindows(string given, string? expected) => Assert.Equal(expected, RdpDrive.SafeName(given));

    [Fact]
    public async Task EndingTheSession_StopsAnUpload_AndLeavesNothing()
    {
        var drive = Drives(_root).Open(_user, Guid.NewGuid())!;
        using var content = new EndlessStream();
        var upload = drive.SaveAsync("big.iso", content, 1000, Ct);
        await content.Started.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await drive.DisposeAsync();

        var error = await Assert.ThrowsAsync<SessionException>(() => upload);
        Assert.Equal(SessionErrorCodes.SessionNotFound, error.Code);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task TooBig_IsRefused()
    {
        await using var drive = Drives(_root).Open(_user, Guid.NewGuid())!;

        await Assert.ThrowsAsync<SessionException>(() => drive.SaveAsync("big.iso", Stream.Null, RdpDrive.MaxFileBytes + 1, Ct));
        await drive.SaveAsync("1.iso", Stream.Null, RdpDrive.MaxFileBytes, Ct);
        await drive.SaveAsync("2.iso", Stream.Null, RdpDrive.MaxFileBytes, Ct);
        await Assert.ThrowsAsync<SessionException>(() => drive.SaveAsync("3.iso", Stream.Null, 1, Ct));
    }

    [Fact]
    public async Task Starting_DeletesDrivesACrashLeft_AndNothingElse()
    {
        var left = Path.Combine(_root, new string('a', 32));
        Directory.CreateDirectory(left);
        await File.WriteAllTextAsync(Path.Combine(left, "secret.txt"), "x", Ct);
        await File.WriteAllTextAsync(left + ".part", "x", Ct);
        Directory.CreateDirectory(Path.Combine(_root, "documents"));
        await File.WriteAllTextAsync(Path.Combine(_root, ".gitkeep"), "", Ct);

        await Drives(_root).StartAsync(Ct);

        Assert.Equal([".gitkeep", "documents"], Directory.GetFileSystemEntries(_root).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Stopping_DeletesOpenDrives()
    {
        var drives = Drives(_root);
        await SaveAsync(drives.Open(_user, Guid.NewGuid())!, "a.txt", "one");

        await drives.StopAsync(Ct);

        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    private static RdpDrives Drives(string? directory, string? guacdPath = null) => new(
        Options.Create(new GuacdSettings { DriveDirectory = directory, DrivePath = guacdPath }),
        new HostingEnvironment { ContentRootPath = Path.GetTempPath() },
        NullLogger<RdpDrives>.Instance);

    private static Task<string> SaveAsync(RdpDrive drive, string name, string text) =>
        drive.SaveAsync(name, new MemoryStream(Encoding.UTF8.GetBytes(text)), text.Length, Ct);

    /// <summary>Gives one byte, then nothing until it's cancelled.</summary>
    private sealed class EndlessStream : MemoryStream
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public override bool CanSeek => false;

        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            _started.TrySetResult();
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
}
