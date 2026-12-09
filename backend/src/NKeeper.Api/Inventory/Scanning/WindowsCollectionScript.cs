using System.Text.Json;
using NKeeper.Api.Contracts.Inventory;
using NKeeper.Api.RemoteSessions;

namespace NKeeper.Api.Inventory.Scanning;

/// <summary>
/// <c>windows_collect.ps1</c>: the read-only PowerShell script that reads a Windows host from inside
/// it, for scans that reach Windows over SSH or Remote Desktop rather than RPC. Its results have the
/// shape of wmi_scan.py's, so they become findings the same way.
/// </summary>
internal static class WindowsCollectionScript
{
    /// <summary>Results go into NKeeper's redirected drive, then the script signs out.</summary>
    public const string RdpMode = "rdp";

    /// <summary>Results are printed between the <see cref="JsonStart"/> and <see cref="JsonEnd"/> lines.</summary>
    public const string StdoutMode = "stdout";

    public const string JsonStart = "@@nkeeper-json";
    public const string JsonEnd = "@@end";

    /// <summary>The script for one run.</summary>
    public static string Text(string mode, string id) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Inventory", "Scanning", "windows_collect.ps1"))
            .Replace("__MODE__", mode, StringComparison.Ordinal)
            .Replace("__ID__", id, StringComparison.Ordinal);

    /// <summary>The results document as findings, or the script's own error.</summary>
    /// <param name="reachedAt">The address NKeeper reached the host on.</param>
    /// <param name="how">A note saying how the results were collected.</param>
    public static ScanFindings Parse(string reachedAt, string json, string how)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw Unreadable();
            }

            if (root.TryGetProperty("error", out var error) && error.GetString() is { Length: > 0 } message)
            {
                throw new SessionException(SessionErrorCodes.ConnectionFailed, message);
            }

            var findings = ImpacketWmiScan.Parse(reachedAt, root);
            return findings with { Notes = [.. findings.Notes, how] };
        }
        catch (JsonException)
        {
            throw Unreadable();
        }
    }

    /// <summary>The JSON between the markers of the script's printed output, or null when it isn't there.</summary>
    public static string? FromOutput(string output)
    {
        var start = output.LastIndexOf(JsonStart + "\n", StringComparison.Ordinal);
        var startCrlf = output.LastIndexOf(JsonStart + "\r\n", StringComparison.Ordinal);
        var (at, length) = startCrlf > start ? (startCrlf, JsonStart.Length + 2) : (start, JsonStart.Length + 1);
        if (at < 0)
        {
            return null;
        }

        var end = output.IndexOf("\n" + JsonEnd, at + length, StringComparison.Ordinal);
        return end < 0 ? null : output[(at + length)..end].Trim();
    }

    private static SessionException Unreadable() => new(SessionErrorCodes.ConnectionFailed, "The collection script's results couldn't be read.");
}
