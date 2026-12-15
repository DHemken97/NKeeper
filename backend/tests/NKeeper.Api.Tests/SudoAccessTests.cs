using NKeeper.Api.Ssh;

namespace NKeeper.Api.Tests;

/// <summary>How a script is run as root with the credential's password, and how sudo's refusals are explained.</summary>
public sealed class SudoAccessTests
{
    [Fact]
    public void AScript_RunsInARootShell_WithThePasswordOnItsInput_NotOnTheCommandLine()
    {
        var command = SudoAccess.AsRoot("echo 'it''s'; $p virsh list");

        // -S: the password comes on the input; -k: sudo always reads it, so none is left for the script;
        // -p '': no prompt in the output. The script is one shell word, run by the login's own shell.
        Assert.Equal("exec sudo -k -S -p '' -- \"${SHELL:-/bin/sh}\" -c 'echo '\\''it'\\'''\\''s'\\''; $p virsh list'", command);
    }

    [Theory]
    [InlineData("sudo: sorry, you must have a tty to run sudo", "requiretty")]
    [InlineData("tester is not in the sudoers file.  This incident will be reported.", "isn't allowed to use sudo")]
    [InlineData("Sorry, user tester is not allowed to execute '/bin/sh -c id -u' as root on san.", "isn't allowed to use sudo")]
    [InlineData("Sorry, try again.\nsudo: no password was provided\nsudo: 1 incorrect password attempt", "didn't accept the saved password")]
    [InlineData("sudo: a password is required", "sudo refused: sudo: a password is required")]
    [InlineData("", "didn't give a root shell")]
    public void SudosRefusals_AreExplained(string error, string expected)
    {
        Assert.Contains(expected, SudoAccess.Explain(error), StringComparison.Ordinal);
    }
}
