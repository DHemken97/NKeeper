using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using NKeeper.Api.Inventory.Scanning;
using Renci.SshNet;

namespace NKeeper.Api.Tests;

/// <summary>
/// The connection capture on a real SSH server, as root through sudo, with a stand-in for tcpdump that
/// can misbehave. A capture once outlived its scan and filled a host's temporary disk: whatever happens,
/// no process and no file may be left. Skipped, not passed, when Docker is unavailable.
/// </summary>
public sealed class ScanLeavesNothingBehindTests : IAsyncLifetime
{
    private const string UserName = "tester", Password = "Ssh-Test-Passw0rd";
    private const int SshPort = 2222;

    /// <summary>Endless traffic, a new connection every line (MODE flood), or a few lines and then silence.</summary>
    private const string FakeTcpdump = """
        #!/bin/sh
        mode=$(cat /fake-mode)
        [ "$mode" != stubborn ] || trap '' TERM
        echo 'eth0  Out ifindex 2 bc:24:11:2d:3c:4e 10.1.1.5.40000 > 10.1.2.9.5432: tcp 0'
        echo 'eth0  Out ifindex 2 bc:24:11:2d:3c:4e 10.1.1.5.40001 > 10.1.2.9.5432: tcp 0'
        echo 'eth0  Out bc:24:11:2d:3c:4e ethertype IPv4 (0x0800), length 76: 10.1.1.5.40002 > 10.1.1.53.53: UDP, length 30'
        [ "$mode" != flood ] || exec awk 'BEGIN { for (;;) { i++; printf "eth0  Out ifindex 2 bc:24:11:2d:3c:4e 10.1.1.5.40000 > 10.%d.%d.%d.443: tcp 0\n", i / 65536 % 256, i / 256 % 256, i % 256 } }'
        while :; do sleep 0.2; done
        """;

    private IContainer? _container;
    private string? _unavailable;

    public async ValueTask InitializeAsync()
    {
        try
        {
            _container = new ContainerBuilder("lscr.io/linuxserver/openssh-server:10.3_p1-r1-ls239")
                .WithEnvironment("PASSWORD_ACCESS", "true")
                .WithEnvironment("USER_NAME", UserName)
                .WithEnvironment("USER_PASSWORD", Password)
                .WithPortBinding(SshPort, assignRandomHostPort: true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged(@"\[ls\.io-init\] done\."))
                .Build();
            await _container.StartAsync();
            await _container.CopyAsync(Encoding.UTF8.GetBytes(FakeTcpdump.ReplaceLineEndings("\n")), "/usr/sbin/tcpdump",
                fileMode: UnixFileModes.UserRead | UnixFileModes.UserWrite | UnixFileModes.UserExecute | UnixFileModes.GroupRead | UnixFileModes.GroupExecute | UnixFileModes.OtherRead | UnixFileModes.OtherExecute);
            await ShellAsync($"echo '{UserName} ALL=(ALL) NOPASSWD: ALL' > /etc/sudoers.d/tester && chmod 440 /etc/sudoers.d/tester");
        }
#pragma warning disable CA1031 // Any failure here means "no SSH server available", which is reported as a skip.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _unavailable = $"These tests need Docker (Testcontainers). Docker was not usable: {ex.GetType().Name}: {ex.Message}";
        }
    }

    [Theory]
    [InlineData("quiet")]
    [InlineData("stubborn")] // ignores being asked to end
    public async Task A_capture_ends_with_its_time(string mode)
    {
        using var client = await ConnectAsync(mode);

        var (seen, problem) = await ConnectionCapture.RunAsync(client, 1, TestContext.Current.CancellationToken);

        Assert.Null(problem);
        Assert.Equal([(2, "10.1.2.9", 5432, "tcp"), (1, "10.1.1.53", 53, "udp")], seen.Select(s => (s.Packets, s.TargetAddress, s.Port, s.Transport)));
        await AssertNothingLeftAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Endless_new_connections_are_cut_off_without_using_the_disk()
    {
        using var client = await ConnectAsync("flood");

        var (seen, problem) = await ConnectionCapture.RunAsync(client, 3, TestContext.Current.CancellationToken);

        Assert.Contains("too much traffic", problem, StringComparison.Ordinal);
        Assert.Equal(5000, seen.Count);
        await AssertNothingLeftAsync(TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("quiet", true)]
    [InlineData("quiet", false)]
    [InlineData("stubborn", true)]
    public async Task A_cancelled_scan_or_a_lost_connection_ends_the_capture(string mode, bool cancel)
    {
        using var client = await ConnectAsync(mode);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var capture = ConnectionCapture.RunAsync(client, ConnectionCapture.MaxSeconds, stop.Token);
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        Assert.NotEmpty(await LeftAsync()); // it was running

        if (cancel)
        {
            await stop.CancelAsync();
        }
        else
        {
            await ShellAsync("pkill -KILL -u tester sshd; pkill -KILL -f 'sshd.*tester'; true");
        }

        await Assert.ThrowsAnyAsync<Exception>(() => capture);
        client.Dispose();
        await AssertNothingLeftAsync(TimeSpan.FromSeconds(ConnectionCapture.KillAfterSeconds + 3));
    }

    private async Task<SshClient> ConnectAsync(string mode)
    {
        if (_unavailable is not null)
        {
            Assert.Skip(_unavailable);
        }

        await ShellAsync($"echo {mode} > /fake-mode; touch /before");
        var client = new SshClient("127.0.0.1", _container!.GetMappedPublicPort(SshPort), UserName, Password);
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        return client;
    }

    private async Task AssertNothingLeftAsync(TimeSpan within)
    {
        var until = DateTime.UtcNow + within;
        string left;
        while ((left = await LeftAsync()).Length > 0 && DateTime.UtcNow < until)
        {
            await Task.Delay(200, TestContext.Current.CancellationToken);
        }

        Assert.Equal(string.Empty, left);
        Assert.Equal(string.Empty, await ShellAsync("find /tmp /var/tmp -type f -newer /before"));
    }

    /// <summary>The capture's processes: tcpdump, its timeout, and the shells and filters around it.</summary>
    private Task<string> LeftAsync() => ShellAsync("ps -eo pid,args | grep -E 'tcpdump|nkeeper-capture|bc:24:11|@@full' | grep -v grep || true");

    private async Task<string> ShellAsync(string script) => (await _container!.ExecAsync(["sh", "-c", script])).Stdout.Trim();

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}
