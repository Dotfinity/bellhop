namespace Bellhop.Tests.TestSupport;

/// <summary>A store's clock that follows a node's, at an offset the test sets, so the two never drift apart by accident.</summary>
internal sealed class FollowingClock : TimeProvider
{
    public TimeProvider? Source { get; set; }

    public TimeSpan Offset { get; set; }

    public override DateTimeOffset GetUtcNow() =>
        (Source ?? throw new InvalidOperationException("Set the clock to follow before the store reads it.")).GetUtcNow() + Offset;
}
