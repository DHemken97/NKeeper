using System.Diagnostics;
using System.Globalization;
using NKeeper.Api.Inventory.Scanning;

namespace NKeeper.Api.Tests;

/// <summary>The Python helper Windows scans run on the NKeeper server. Skipped, not passed, without Python.</summary>
public sealed class ImpacketHelperTests
{
    [Fact]
    public async Task Stopping_a_scan_ends_its_helper()
    {
        var python = OperatingSystem.IsWindows() ? "python" : "python3";
        try
        {
            using var probe = Process.Start(new ProcessStartInfo(python, "--version") { RedirectStandardOutput = true, RedirectStandardError = true })!;
            await probe.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.SkipWhen(probe.ExitCode != 0, "Needs Python.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Skip("Needs Python.");
        }

        var folder = Directory.CreateTempSubdirectory("nkeeper-helper");
        var before = Environment.GetEnvironmentVariable("NKEEPER_WMI_PYTHON");
        try
        {
            var (script, pidFile) = (Path.Combine(folder.FullName, "slow.py"), Path.Combine(folder.FullName, "pid"));
            await File.WriteAllTextAsync(
                script, "import os, sys, time\nwith open(sys.argv[0][:-7] + 'pid.new', 'w') as f: f.write(str(os.getpid()))\nos.rename(sys.argv[0][:-7] + 'pid.new', sys.argv[0][:-7] + 'pid')\ntime.sleep(60)\n",
                TestContext.Current.CancellationToken);
            Environment.SetEnvironmentVariable("NKEEPER_WMI_PYTHON", python);
            using var stop = new CancellationTokenSource();
            var run = ImpacketHelper.RunAsync(script, new { }, TimeSpan.FromSeconds(60), "unavailable", "timed out", stop.Token);
            for (var i = 0; i < 150 && !File.Exists(pidFile); i++)
            {
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }

            using var helper = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(pidFile, TestContext.Current.CancellationToken), CultureInfo.InvariantCulture));
            await stop.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            Assert.True(helper.WaitForExit(5000), "The helper was left running.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("NKEEPER_WMI_PYTHON", before);
            folder.Delete(recursive: true);
        }
    }
}
