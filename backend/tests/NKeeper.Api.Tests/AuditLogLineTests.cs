using NKeeper.Api.Auditing;

namespace NKeeper.Api.Tests;

/// <summary>The audit trail's copy in the service log: one event, one line.</summary>
public sealed class AuditLogLineTests
{
    [Fact]
    public void LoggedAuditValues_CantStartAForgedLogLine()
    {
        Assert.Equal("web01 audit action=auth.signin user=admin", AuditLog.OneLine("web01\naudit action=auth.signin user=admin"));
        Assert.Equal("a b c", AuditLog.OneLine("a\rb\tc"));
        Assert.Equal("plain", AuditLog.OneLine("plain"));
        Assert.Null(AuditLog.OneLine(null));
    }
}
