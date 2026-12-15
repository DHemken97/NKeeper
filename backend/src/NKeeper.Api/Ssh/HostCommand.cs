using System.Text;
using Renci.SshNet;

namespace NKeeper.Api.Ssh;

/// <summary>
/// A command run on a Linux host for NKeeper's tools. When the login isn't root, can't use sudo
/// without a password, and the credential has a password for sudo, the whole script runs in a root
/// shell (<c>sudo -S $SHELL -c '…'</c>, the login's own shell, as without sudo) that's given the password on its input, so it never appears in
/// a command line. Inside that shell the scripts' own <c>$p</c> is empty, as for a root login.
/// Otherwise it's an ordinary command and the scripts use sudo only where it needs no password.
/// </summary>
internal sealed class HostCommand : IDisposable
{
    private readonly SshCommand _command;
    private readonly string? _sudoPassword;

    private HostCommand(SshCommand command, string? sudoPassword)
    {
        _command = command;
        _sudoPassword = sudoPassword;
    }

    /// <summary>Creates the command, finding out first (once per connection) whether it needs the sudo password.</summary>
    public static async Task<HostCommand> CreateAsync(SshClient client, string script, CancellationToken cancellationToken)
    {
        var password = client is TunneledSshClient { Sudo: { } sudo } ? await sudo.PasswordNeededAsync(client, cancellationToken) : null;
        return new HostCommand(client.CreateCommand(password is null ? script : SudoAccess.AsRoot(script)), password);
    }

    /// <summary>Whether the command runs in a root shell started with the saved password.</summary>
    public bool UsesSudoPassword => _sudoPassword is not null;

    public TimeSpan CommandTimeout
    {
        get => _command.CommandTimeout;
        set => _command.CommandTimeout = value;
    }

    public string Result => _command.Result;

    public string Error => _command.Error;

    public int? ExitStatus => _command.ExitStatus;

    public Stream OutputStream => _command.OutputStream;

    /// <summary>Runs the command to the end; its input is only the sudo password, if any.</summary>
    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        var running = _command.ExecuteAsync(cancellationToken);
        if (_sudoPassword is not null)
        {
            await using var input = _command.CreateInputStream();
            await SudoAccess.WritePasswordAsync(input, _sudoPassword, running, cancellationToken);
        }

        await running;
    }

    /// <summary>Starts the command and returns its input, for commands that read it (after the sudo password, if any).</summary>
    public async Task<(Task Running, Stream Input)> StartAsync(CancellationToken cancellationToken)
    {
        var running = _command.ExecuteAsync(cancellationToken);
        var input = _command.CreateInputStream();
        if (_sudoPassword is not null)
        {
            await SudoAccess.WritePasswordAsync(input, _sudoPassword, running, cancellationToken);
        }

        return (running, input);
    }

    public void Dispose() => _command.Dispose();
}

/// <summary>
/// Whether a connection's commands need the credential's password for sudo, found out once (on the
/// first command that could need it) and kept for the connection.
/// </summary>
internal sealed class SudoAccess(string password) : IDisposable
{
    private const string Root = "@@root", NoPassword = "@@nopasswd", Password = "@@password";

    private readonly SemaphoreSlim _checking = new(1, 1);
    private bool _checked;
    private bool _useIt;

    /// <summary>How a login gets root for NKeeper's tools, for messages.</summary>
    public const string Ways =
        "sign in as root, or as a user who may use sudo: without a password, or with the password saved on the credential (for a login with an SSH key, its sudo password)";

    /// <summary>Why sudo didn't take the saved password, when it didn't; null otherwise.</summary>
    public string? Problem { get; private set; }

    /// <summary>
    /// The script as root, through sudo given the password on its input. <c>-k</c>: always asks, so
    /// the password is never left over for the script's own input when sudo remembers an earlier one.
    /// </summary>
    internal static string AsRoot(string script) =>
        $"exec sudo -k -S -p '' -- \"${{SHELL:-/bin/sh}}\" -c {SshScript.Quote(script)}";

    internal static async Task WritePasswordAsync(Stream input, string password, Task running, CancellationToken cancellationToken)
    {
        try
        {
            await input.WriteAsync(Encoding.UTF8.GetBytes(password + "\n"), cancellationToken);
            await input.FlushAsync(cancellationToken);
        }
        catch (Exception) when (running.IsCompleted)
        {
            // It already ended (or failed to start): its own result says why.
        }
    }

    /// <returns>The password, when commands need it; null when the login is root, sudo needs no password, or sudo refused it.</returns>
    public async Task<string?> PasswordNeededAsync(SshClient client, CancellationToken cancellationToken)
    {
        if (_checked)
        {
            return _useIt ? password : null;
        }

        await _checking.WaitAsync(cancellationToken);
        try
        {
            if (!_checked)
            {
                _useIt = await CheckAsync(client, cancellationToken);
                _checked = true;
            }

            return _useIt ? password : null;
        }
        finally
        {
            _checking.Release();
        }
    }

    private async Task<bool> CheckAsync(SshClient client, CancellationToken cancellationToken)
    {
        using (var probe = client.CreateCommand(
            $"if [ \"$(id -u)\" = 0 ]; then echo {Root}; elif sudo -n true 2>/dev/null; then echo {NoPassword}; elif command -v sudo >/dev/null 2>&1; then echo {Password}; fi"))
        {
            probe.CommandTimeout = TimeSpan.FromSeconds(30);
            await probe.ExecuteAsync(cancellationToken);
            if (probe.Result.Trim() != Password)
            {
                // Root, sudo without a password, no sudo at all, or not a POSIX shell: as before.
                return false;
            }
        }

        if (password.Contains('\n', StringComparison.Ordinal) || password.Contains('\r', StringComparison.Ordinal))
        {
            // sudo reads one line: the rest would be left for the script.
            Problem = "the saved password has a line break, which sudo can't be given";
            return false;
        }

        // cat prints whatever sudo left of its input: nothing, when sudo read the password. When it didn't
        // ask (e.g. a NOPASSWD rule for the shell), the password would reach the scripts' input instead,
        // so it isn't used at all. What cat printed is never kept or shown.
        using var test = client.CreateCommand(AsRoot("id -u; cat"));
        test.CommandTimeout = TimeSpan.FromSeconds(30);
        var running = test.ExecuteAsync(cancellationToken);
        await using (var input = test.CreateInputStream())
        {
            await WritePasswordAsync(input, password, running, cancellationToken);
        }

        await running;
        if (test.ExitStatus == 0 && test.Result == "0\n")
        {
            return true;
        }

        Problem = test.ExitStatus == 0
            ? "sudo on this host didn't ask for the password, so NKeeper doesn't send it"
            : Explain(test.Error);
        return false;
    }

    public void Dispose() => _checking.Dispose();

    /// <summary>Why the connection has no root, when NKeeper tried sudo with the saved password; empty otherwise. Starts with a space.</summary>
    public static string Tried(SshClient client) =>
        client is TunneledSshClient { Sudo.Problem: { } problem } ? $" NKeeper tried sudo with the credential's saved password, but {problem}." : string.Empty;

    /// <summary>sudo's complaint, as a reason to show.</summary>
    internal static string Explain(string error)
    {
        var text = error.Trim();
        if (text.Contains("tty", StringComparison.OrdinalIgnoreCase))
        {
            return "sudo on this host only works from a terminal (\"Defaults requiretty\" in /etc/sudoers): remove that line, or exempt this user with \"Defaults:<user> !requiretty\"";
        }

        if (text.Contains("not in the sudoers", StringComparison.OrdinalIgnoreCase) || text.Contains("not allowed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("may not run sudo", StringComparison.OrdinalIgnoreCase))
        {
            return "this user isn't allowed to use sudo on this host";
        }

        if (text.Contains("incorrect password", StringComparison.OrdinalIgnoreCase) || text.Contains("try again", StringComparison.OrdinalIgnoreCase)
            || text.Contains("no password was provided", StringComparison.OrdinalIgnoreCase))
        {
            return "sudo didn't accept the saved password (set the credential's sudo password if it isn't the login password)";
        }

        var first = text.Split('\n')[0].Trim().TrimEnd('.');
        return first.Length > 0 ? $"sudo refused: {first}" : "sudo didn't give a root shell";
    }
}
