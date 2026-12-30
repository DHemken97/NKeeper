using System.Net.Sockets;
using System.Text;
using NKeeper.Api.RemoteSessions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace NKeeper.Api.Ssh;

/// <summary>SSH authentication and error messages shared by terminal sessions and KVM hosts.</summary>
internal static class SshAuthentication
{
    /// <summary>Windows OpenSSH accepts DOMAIN\user for domain accounts.</summary>
    public static string UserName(SessionTarget target) => target.Domain is null ? target.Username : $"{target.Domain}\\{target.Username}";

    public static List<AuthenticationMethod> CreateMethods(string username, SessionTarget target)
    {
        var methods = new List<AuthenticationMethod>();
        if (target.PrivateKey is not null)
        {
            methods.Add(new PrivateKeyAuthenticationMethod(username, LoadPrivateKey(target.PrivateKey, target.Password)));
        }

        if (target.Password is { } password)
        {
            methods.Add(new PasswordAuthenticationMethod(username, password));
            // Many servers (e.g. Ubuntu's default) only offer passwords through keyboard-interactive.
            var keyboardInteractive = new KeyboardInteractiveAuthenticationMethod(username);
            keyboardInteractive.AuthenticationPrompt += (_, e) =>
            {
                foreach (var prompt in e.Prompts)
                {
                    prompt.Response = password;
                }
            };
            methods.Add(keyboardInteractive);
        }

        return methods;
    }

    /// <summary>Loads a key; the credential's password doubles as the key's passphrase.</summary>
    private static PrivateKeyFile LoadPrivateKey(string privateKey, string? passphrase)
    {
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(privateKey));
            return string.IsNullOrEmpty(passphrase) ? new PrivateKeyFile(stream) : new PrivateKeyFile(stream, passphrase);
        }
        catch (Exception ex) when (ex is SshException or ArgumentException or InvalidOperationException or FormatException or NotSupportedException)
        {
            throw new SessionException(
                SessionErrorCodes.InvalidPrivateKey,
                "The SSH private key couldn't be read. Check its format, and that the credential's password is the key's passphrase if it has one.");
        }
    }

    public static SessionException TranslateConnectError(Exception ex, SessionTarget target, string username) => ex switch
    {
        SshAuthenticationException => new(SessionErrorCodes.AuthenticationFailed, $"Authentication failed for {username}. Check the username, password or key.", ex),
        SocketException socket => new(SessionErrorCodes.ConnectionFailed, $"Couldn't connect to {target.Address}:{target.Port} ({SocketErrors.Describe(socket.SocketErrorCode, "SSH")}).", ex),
        SshOperationTimeoutException or OperationCanceledException or TimeoutException =>
            new(SessionErrorCodes.Timeout, $"Timed out connecting to {target.Address}:{target.Port}.", ex),
        SshConnectionException connection => new(SessionErrorCodes.ConnectionFailed, $"The SSH connection failed: {connection.Message}", ex),
        // OpenSSL refusing a SHA-1 signature: the server only signs its host key with ssh-rsa (OpenSSH before 7.2).
        System.Security.Cryptography.CryptographicException crypto when crypto.Message.Contains("invalid digest", StringComparison.OrdinalIgnoreCase) =>
            new(SessionErrorCodes.ConnectionFailed,
                $"Couldn't open an SSH session to {target.Address}:{target.Port}: the server signs its host key only with SHA-1 (ssh-rsa), which the NKeeper server's " +
                "operating system no longer accepts. Update SSH on that server (OpenSSH 7.2 or later signs with SHA-2), or allow SHA-1 on the NKeeper server " +
                "(on RHEL-like systems: update-crypto-policies --set DEFAULT:SHA1).",
                ex),
        // Something unexpected: say what, so it can be acted on without the server's logs.
        _ => new(SessionErrorCodes.ConnectionFailed, $"Couldn't open an SSH session to {target.Address}:{target.Port} ({ex.GetType().Name}: {ex.Message.TrimEnd('.')}).", ex),
    };
}
