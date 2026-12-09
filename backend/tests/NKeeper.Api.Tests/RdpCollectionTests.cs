using NKeeper.Api.Desktop;
using NKeeper.Api.RemoteSessions;

namespace NKeeper.Api.Tests;

/// <summary>The internal scan over Remote Desktop: what is typed, what is uploaded, and how its results are read.</summary>
public sealed class RdpCollectionTests
{
    [Fact]
    public void Command_FitsTheRunBoxAndReadsTheScriptFromNKeepersDrive()
    {
        var command = RdpCollection.Command("0123456789ab");

        // The Run box takes at most 259 characters.
        Assert.True(command.Length <= 259, $"{command.Length} characters");
        Assert.Contains(@"\\tsclient\NKeeper\collect-0123456789ab.ps1", command, StringComparison.Ordinal);
        // Typed as keystrokes: printable ASCII only.
        Assert.All(command, c => Assert.InRange(c, ' ', '~'));
    }

    [Fact]
    public void Script_CarriesTheRunsIdAndSignsOut()
    {
        var script = RdpCollection.Script("0123456789ab");

        Assert.DoesNotContain("__ID__", script, StringComparison.Ordinal);
        Assert.Contains("$id = '0123456789ab'", script, StringComparison.Ordinal);
        Assert.Contains("logoff.exe", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_ReadsTheScriptsResultsLikeAWmiScan()
    {
        const string json = """
            {"system":[{"DNSHostName":"app01","Name":"APP01","Manufacturer":"Microsoft Corporation","Model":"Virtual Machine","NumberOfLogicalProcessors":4,"TotalPhysicalMemory":8589398016}],
             "os":[{"Caption":"Microsoft Windows Server 2019 Standard","Version":"10.0.17763"}],
             "adapters":[{"IPAddress":["10.0.0.5","fe80::1"],"MACAddress":"00:15:5D:01:02:03"}],
             "users":[{"Name":"Administrator","FullName":null,"SID":"S-1-5-21-1-2-3-500"}],
             "bios":[{"SerialNumber":"1234"}],
             "memory":[{"Capacity":8589934592}],
             "ports":[{"LocalAddress":"0.0.0.0","LocalPort":3389},{"LocalAddress":"127.0.0.1","LocalPort":5000},{"LocalAddress":"::","LocalPort":1433}],
             "sqlInstances":[{"name":"MSSQLSERVER","enabled":1,"tcpPort":"1433","dynamicPort":""}],
             "notes":[]}
            """;

        var findings = RdpCollection.Parse("10.0.0.5", json);

        Assert.Equal("app01", findings.Hostname);
        Assert.Equal("10.0.0.5", findings.IpAddress);
        Assert.Equal("00:15:5d:01:02:03", findings.MacAddress, ignoreCase: true);
        Assert.Equal("Microsoft Windows Server 2019 Standard 10.0.17763", findings.OperatingSystem);
        Assert.Equal("hyperv", findings.Virtualization);
        Assert.Null(findings.SerialNumber);
        Assert.Equal(4, findings.CpuCores);
        Assert.Equal(8192, findings.MemoryMiB);
        Assert.Equal([1433, 3389], findings.Ports.Select(p => p.Port).Order());
        Assert.Equal("Administrator", Assert.Single(findings.Users).Username);
        Assert.Contains(findings.Notes, n => n.Contains("Remote Desktop", StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_ReportsTheScriptsOwnError()
    {
        var error = Assert.Throws<SessionException>(() =>
            RdpCollection.Parse("10.0.0.5", """{"error":"The collection script failed on the server: Access denied","kind":"error"}"""));

        Assert.Equal(SessionErrorCodes.ConnectionFailed, error.Code);
        Assert.Contains("Access denied", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_RefusesResultsThatArentJson()
    {
        var error = Assert.Throws<SessionException>(() => RdpCollection.Parse("10.0.0.5", "not json"));

        Assert.Contains("couldn't be read", error.Message, StringComparison.Ordinal);
    }
}
