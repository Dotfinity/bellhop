using Bellhop.Notifications;

namespace Bellhop.Tests.Notifications;

/// <summary>The notification lease as a value: printed, as a log line or an exception might, it never shows its token.</summary>
public sealed class NotificationLeaseTests
{
    [Fact]
    [Trait("Req", "INV-411")]
    public void APrintedLease_NamesItsNodeAndExpiry_ButNeverItsToken()
    {
        var lease = new NotificationLease("0000000000000000042", "web-1:7:abcd", new DateTimeOffset(2026, 11, 21, 10, 0, 0, TimeSpan.Zero));

        lease.ToString().Should().Contain("web-1:7:abcd").And.Contain("2026-11-21T10:00:00").And.NotContain("0000000000000000042");
    }
}
