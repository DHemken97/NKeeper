using NKeeper.Api.Inventory.Scanning;
using NKeeper.Api.RemoteSessions;

namespace NKeeper.Api.Tests;

/// <summary>Internal scans over SSH that land in Windows (OpenSSH for Windows): telling the shell, and reading the results.</summary>
public sealed class WindowsSshScanTests
{
    [Fact]
    public void PowerShellsClixmlErrors_AreReadAsText()
    {
        const string clixml = "#< CLIXML\r\n<Objs Version=\"1.1.0.1\"><Obj S=\"progress\" RefId=\"0\"></Obj>"
            + "<S S=\"Error\">Access is denied. &amp; more_x000D__x000A_</S><S S=\"Error\">At line:1_x000D__x000A_</S></Objs>";

        Assert.Equal("Access is denied. & more At line:1", WindowsSshScan.ErrorText(clixml));
        Assert.Equal("plain error", WindowsSshScan.ErrorText(" plain error \n"));
    }

    [Theory]
    // cmd expands %OS% and leaves $env:OS; PowerShell expands $env:OS and prints each word on a line.
    [InlineData("Windows_NT $env:OS $SHELL\r\n", true, "cmd")]
    [InlineData("%OS%\r\nWindows_NT\r\n\r\n", true, "PowerShell")]
    [InlineData("%OS% :OS /bin/bash\n", false, "bash")]
    [InlineData("%OS% :OS /usr/bin/zsh\n", false, "zsh")]
    [InlineData("%OS% :OS\n", false, null)]
    public void TheShellProbe_TellsWindowsFromUnix(string output, bool windows, string? shell)
    {
        var login = WindowsSshScan.ParseProbe(output);

        Assert.Equal(windows, login.IsWindows);
        Assert.Equal(shell, login.Shell);
    }

    [Fact]
    public void WindowsOverSsh_ReadsTheResultsBetweenTheMarkers()
    {
        const string output = "Windows PowerShell banner\r\n\n@@nkeeper-json\n" +
            """{"system":[{"DNSHostName":"win01","Name":"WIN01","NumberOfLogicalProcessors":2}],"os":[{"Caption":"Microsoft Windows Server 2022 Standard","Version":"10.0.20348"}],"adapters":[{"IPAddress":["10.0.0.9"],"MACAddress":"00:15:5D:00:00:09"}],"users":[],"ports":[{"LocalAddress":"0.0.0.0","LocalPort":22}],"notes":[]}""" +
            "\n@@end\n";

        var findings = WindowsSshScan.Parse("10.0.0.9", output, null, new LoginShell(true, "PowerShell"));

        Assert.Equal("win01", findings.Hostname);
        Assert.Equal("Microsoft Windows Server 2022 Standard 10.0.20348", findings.OperatingSystem);
        Assert.Equal([22], findings.Ports.Select(p => p.Port));
        Assert.Contains(findings.Notes, n => n.Contains("landed in PowerShell", StringComparison.Ordinal));
    }

    [Fact]
    public void WindowsOverSsh_WithoutPowerShell_IsExplained()
    {
        var error = Assert.Throws<SessionException>(() =>
            WindowsSshScan.Parse("10.0.0.9", "", "'powershell' is not recognized as an internal or external command", new LoginShell(true, "cmd")));

        Assert.Contains("Windows PowerShell", error.Message, StringComparison.Ordinal);
        Assert.Contains("not recognized", error.Message, StringComparison.Ordinal);
    }
}
