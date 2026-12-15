using System.Security.Cryptography;
using NKeeper.Api.RemoteSessions;
using NKeeper.Api.Ssh;
using NKeeper.Infrastructure.Inventory;

namespace NKeeper.Api.Tests;

/// <summary>What a user is told when an SSH connection can't be opened.</summary>
public sealed class SshConnectErrorTests
{
    private static readonly SessionTarget Target = new(
        Guid.NewGuid(), "10.0.0.7", 22, null!, "root", null, "secret", null, "host", [], ServiceProtocol.Ssh);

    [Fact]
    public void AServerThatSignsOnlyWithSha1_IsExplained()
    {
        var error = SshAuthentication.TranslateConnectError(
            new CryptographicException("error:03000098:digital envelope routines::invalid digest"), Target, "root");

        Assert.Equal(SessionErrorCodes.ConnectionFailed, error.Code);
        Assert.StartsWith("Couldn't open an SSH session to 10.0.0.7:22: the server signs its host key only with SHA-1 (ssh-rsa)", error.Message, StringComparison.Ordinal);
        Assert.Contains("update-crypto-policies --set DEFAULT:SHA1", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnyOtherCryptographicFailure_SaysWhatItWas()
    {
        var error = SshAuthentication.TranslateConnectError(new CryptographicException("bad key"), Target, "root");

        Assert.Equal("Couldn't open an SSH session to 10.0.0.7:22 (CryptographicException: bad key).", error.Message);
    }
}
