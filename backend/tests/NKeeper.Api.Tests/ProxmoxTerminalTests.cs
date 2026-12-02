using NKeeper.Api.Kvm;
using NKeeper.Api.Tests.Infrastructure;

namespace NKeeper.Api.Tests;

/// <summary>
/// What a Proxmox terminal types into the node's shell, run on a host made to look like a Proxmox node
/// of a two-node cluster (pve1, with container 101 and VM 102; pve2, with container 103), with fake
/// <c>pct</c>, <c>qm</c> and <c>ssh</c> that say how they were called.
/// </summary>
public sealed class ProxmoxTerminalTests(LinuxToolsServerFixture linux) : IClassFixture<LinuxToolsServerFixture>
{
    private const string Cluster =
        "set -e; rm -rf /etc/pve /var/lib/fake-pve; mkdir -p /etc/pve/nodes/pve1/lxc /etc/pve/nodes/pve1/qemu-server /etc/pve/nodes/pve2/lxc /var/lib/fake-pve; "
        + "ln -s nodes/pve1/lxc /etc/pve/lxc; ln -s nodes/pve1/qemu-server /etc/pve/qemu-server; "
        + "touch /etc/pve/nodes/pve1/lxc/101.conf /etc/pve/nodes/pve1/qemu-server/102.conf /etc/pve/nodes/pve2/lxc/103.conf; "
        + "for t in pct qm ssh; do printf '#!/bin/sh\necho \"ran %s $*\"\n' $t > /var/lib/fake-pve/$t; chmod +x /var/lib/fake-pve/$t; done";

    [Theory]
    [InlineData(101, "ran pct enter 101")]
    [InlineData(102, "ran qm terminal 102")]
    [InlineData(103, "ran ssh -t -o BatchMode=yes -o HostKeyAlias=pve2 root@pve2 pct enter 103")]
    public async Task TheGuest_IsEntered_OnTheNodeItRunsOn(int vmId, string ran)
    {
        var (exitCode, output) = await RunAsync(vmId);

        Assert.Equal(0, exitCode);
        Assert.Contains(ran, output, StringComparison.Ordinal);
        Assert.DoesNotContain("Press Enter", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGuestNotOnTheCluster_SaysSo()
    {
        var (exitCode, output) = await RunAsync(999);

        Assert.Equal(1, exitCode);
        Assert.Contains("Guest 999 is not on this Proxmox cluster.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("ran ", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhenEnteringFails_TheMessageWaitsForEnter()
    {
        linux.SkipIfUnavailable();
        Assert.Equal(0, (await linux.RunAsync(Cluster + "; printf '#!/bin/sh\necho CT 101 not running\nexit 2\n' > /var/lib/fake-pve/pct")).ExitCode);

        var (_, output) = await linux.RunAsync($"PATH=/var/lib/fake-pve:$PATH; export PATH; {ProxmoxHost.TerminalCommand(101).TrimEnd()} < /dev/null");

        Assert.Contains("CT 101 not running", output, StringComparison.Ordinal);
        Assert.Contains("Press Enter to close.", output, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCommand_StaysOutOfTheShellsHistory_AndRunsOnce() =>
        Assert.Matches(@"^ exec sh -c '[^'\n]*'\n$", ProxmoxHost.TerminalCommand(101));

    private async Task<(long ExitCode, string Output)> RunAsync(int vmId)
    {
        linux.SkipIfUnavailable();
        Assert.Equal(0, (await linux.RunAsync(Cluster)).ExitCode);
        return await linux.RunAsync($"PATH=/var/lib/fake-pve:$PATH; export PATH; {ProxmoxHost.TerminalCommand(vmId).TrimEnd()} < /dev/null");
    }
}
