using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// What a store answers a promotion with: the jobs it moved, kept as given, and how soon the next one falls due, which is
/// later than the store's time or not reported at all.
/// </summary>
public sealed class JobPromotionTests
{
    public static TheoryData<TimeSpan> NotLater => new(TimeSpan.Zero, TimeSpan.FromTicks(-1), TimeSpan.MinValue);

    [Fact]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "TECH-31")]
    public void AResult_KeepsTheMovedJobsAsGiven_AndTheNextDueTime()
    {
        IReadOnlyList<JobId> moved = [Payloads.NthId(2), Payloads.NthId(1)];

        var promotion = new JobPromotion(moved, TimeSpan.FromTicks(1));

        promotion.Promoted.Should().BeSameAs(moved);
        promotion.NextDueIn.Should().Be(TimeSpan.FromTicks(1));
        new JobPromotion([], null).NextDueIn.Should().BeNull("nothing falls due within the look-ahead");
    }

    [Fact]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "TECH-31")]
    public void AResultWithoutItsList_IsRefused()
    {
        FluentActions.Invoking(() => new JobPromotion(null!, null)).Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("promoted");
    }

    [Theory]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(NotLater))]
    public void ANextDueTimeThatIsNotLaterThanTheStoresTime_IsRefused(TimeSpan nextDueIn)
    {
        FluentActions.Invoking(() => new JobPromotion([], nextDueIn)).Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("nextDueIn");
    }
}
