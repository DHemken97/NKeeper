using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using NKeeper.Api.Contracts.Inventory;
using NKeeper.Api.RemoteSessions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace NKeeper.Api.Inventory.Scanning;

/// <summary>Where an SSH login lands: Windows (OpenSSH for Windows) or a Unix shell, and which shell.</summary>
/// <param name="Shell">"cmd" or "PowerShell" on Windows; the login shell's name (e.g. "bash") elsewhere, when it said.</param>
internal sealed record LoginShell(bool IsWindows, string? Shell);

/// <summary>
/// The internal scan over SSH for Windows hosts running OpenSSH for Windows, whose logins land in cmd
/// or PowerShell rather than a POSIX shell. PowerShell runs <c>windows_collect.ps1</c>, sent on its
/// stdin (never on the command line, which cmd caps at 8191 characters), and prints the results.
/// </summary>
internal static partial class WindowsSshScan
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(90);

    /// <summary>
    /// One command every shell runs and answers differently: cmd expands <c>%OS%</c>, PowerShell
    /// expands <c>$env:OS</c> (both "Windows_NT"), and a Unix shell expands only <c>$SHELL</c>.
    /// </summary>
    internal const string Probe = "echo %OS% $env:OS $SHELL";

    /// <summary>Reads the probe's output.</summary>
    internal static LoginShell ParseProbe(string output)
    {
        var text = output.Trim();
        if (text.Contains("Windows_NT", StringComparison.OrdinalIgnoreCase))
        {
            // cmd leaves $env:OS as it is; PowerShell leaves %OS% (and prints each word on a line).
            return new LoginShell(true, text.Contains("$env:OS", StringComparison.Ordinal) ? "cmd" : "PowerShell");
        }

        var shell = text.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault(w => w.StartsWith('/'));
        return new LoginShell(false, shell is null ? null : shell[(shell.LastIndexOf('/') + 1)..]);
    }

    public static async Task<LoginShell> DetectAsync(SshClient client, CancellationToken cancellationToken)
    {
        using var command = client.CreateCommand(Probe);
        command.CommandTimeout = TimeSpan.FromSeconds(20);
        try
        {
            await command.ExecuteAsync(cancellationToken);
        }
        catch (SshOperationTimeoutException)
        {
            throw new SessionException(SessionErrorCodes.Timeout, "The host didn't answer over SSH in time.");
        }

        return ParseProbe(command.Result);
    }

    /// <summary>
    /// PowerShell reading its script from stdin. The bootstrap is encoded so cmd and PowerShell, as the
    /// login shell, pass it on untouched (neither quotes the other's way).
    /// </summary>
    internal static string Command() =>
        "powershell -NoProfile -NonInteractive -EncodedCommand "
        + Convert.ToBase64String(Encoding.Unicode.GetBytes("$ProgressPreference = 'SilentlyContinue'; $s = [Console]::In.ReadToEnd(); Invoke-Expression $s"));

    public static async Task<ScanFindings> RunAsync(SshClient client, string reachedAt, LoginShell shell, CancellationToken cancellationToken)
    {
        var script = WindowsCollectionScript.Text(WindowsCollectionScript.StdoutMode, Guid.NewGuid().ToString("N")[..12]);
        using var command = client.CreateCommand(Command());
        command.CommandTimeout = CommandTimeout;
        try
        {
            var running = command.ExecuteAsync(cancellationToken);
            await using (var input = command.CreateInputStream())
            {
                // The end of input is what lets PowerShell's ReadToEnd return.
                await input.WriteAsync(Encoding.UTF8.GetBytes(script), cancellationToken);
            }

            await running;
        }
        catch (SshOperationTimeoutException)
        {
            throw new SessionException(SessionErrorCodes.Timeout, "The host didn't finish the scan in time.");
        }

        return Parse(reachedAt, command.Result, command.Error, shell);
    }

    internal static ScanFindings Parse(string reachedAt, string output, string? error, LoginShell shell)
    {
        if (WindowsCollectionScript.FromOutput(output) is not { } json)
        {
            var detail = ErrorText(error) is { Length: > 0 } e ? $" PowerShell said: {e[..Math.Min(e.Length, 300)]}" : "";
            throw new SessionException(
                SessionErrorCodes.ConnectionFailed,
                $"SSH logged in to Windows ({shell.Shell}), but the collection script didn't run. It needs Windows PowerShell (powershell.exe) on the host.{detail}");
        }

        return WindowsCollectionScript.Parse(
            reachedAt, json, $"Windows over SSH: the login landed in {shell.Shell}, so NKeeper ran a read-only PowerShell script there.");
    }

    /// <summary>
    /// What went wrong, from stderr. PowerShell started by sshd writes it as CLIXML (with progress
    /// records), so only its error strings are kept, with their line-break escapes undone.
    /// </summary>
    internal static string ErrorText(string? error)
    {
        var text = (error ?? "").Trim();
        if (!text.StartsWith("#< CLIXML", StringComparison.Ordinal))
        {
            return text;
        }

        var errors = ClixmlError().Matches(text)
            .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value).Replace("_x000D_", "", StringComparison.Ordinal).Replace("_x000A_", " ", StringComparison.Ordinal).Trim());
        return string.Join(" ", errors).Trim();
    }

    [GeneratedRegex("<S S=\"Error\">(.*?)</S>", RegexOptions.Singleline)]
    private static partial Regex ClixmlError();
}
