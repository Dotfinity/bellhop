using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>The jobs-list query: what it keeps, and the queries no store could match or keep, refused up front.</summary>
public sealed class JobQueryTests
{
    // A value a rejection must not quote: names, queues, tags and correlation ids can carry business data.
    private const string _secret = "s3cr3t-value";

    [Fact]
    [Trait("Req", "REQ-308")]
    public void AQueryWithNoCriterion_HasEveryCriterionNull()
    {
        var query = new JobQuery();

        query.State.Should().BeNull();
        query.Names.Should().BeNull();
        new[] { query.Queue, query.Tag, query.CorrelationId }.Should().AllSatisfy(c => c.Should().BeNull());
        query.ParentId.Should().BeNull();
        query.CreatedFrom.Should().BeNull();
        query.CreatedBefore.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-308")]
    public void TheCriteriaGiven_AreKept()
    {
        var parent = new JobId("0000000000000000007");
        var from = ConformanceTime.Start;
        var before = ConformanceTime.Start.AddHours(1);

        var query = new JobQuery(JobState.Unroutable, ["PlainJob", "send-email"], "mail", " ", "order-42", parent, from, before);

        query.State.Should().Be(JobState.Unroutable);
        query.Names.Should().Equal("PlainJob", "send-email");
        (query.Queue, query.Tag, query.CorrelationId, query.ParentId).Should().Be(("mail", " ", "order-42", parent));
        (query.CreatedFrom, query.CreatedBefore).Should().Be(((DateTimeOffset?)from, (DateTimeOffset?)before));
    }

    [Fact]
    [Trait("Req", "REQ-308")]
    public void TheNames_AreCopied_SoChangingTheCallersListLaterChangesNothing()
    {
        var names = new List<string> { "PlainJob" };

        var query = new JobQuery(names: names);
        names.Add("Other");
        names[0] = "Changed";

        query.Names.Should().Equal("PlainJob");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(-3)]
    [Trait("Req", "REQ-308")]
    public void TheTimes_AreKeptAsTheSameInstantsWithAZeroOffset(int offsetHours)
    {
        var offset = TimeSpan.FromHours(offsetHours);
        var from = ConformanceTime.Start.ToOffset(offset);
        var before = ConformanceTime.Start.AddTicks(1).ToOffset(offset);

        var query = new JobQuery(createdFrom: from, createdBefore: before);

        query.CreatedFrom!.Value.Offset.Should().Be(TimeSpan.Zero);
        query.CreatedBefore!.Value.Offset.Should().Be(TimeSpan.Zero);
        (query.CreatedFrom.Value.UtcTicks, query.CreatedBefore.Value.UtcTicks).Should().Be((from.UtcTicks, before.UtcTicks));
    }

    [Fact]
    [Trait("Req", "REQ-308")]
    public void EveryDefinedState_IsAccepted()
    {
        foreach (var state in Enum.GetValues<JobState>())
        {
            new JobQuery(state: state).State.Should().Be(state);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(99)]
    [Trait("Req", "REQ-308")]
    public void AnUndefinedState_IsRefused(int value) =>
        FluentActions.Invoking(() => new JobQuery(state: (JobState)value))
            .Should().ThrowExactly<ArgumentOutOfRangeException>().WithParameterName("state");

    [Fact]
    [Trait("Req", "REQ-308")]
    public void NoNames_IsRefused_SinceNoJobCouldMatch() =>
        FluentActions.Invoking(() => new JobQuery(names: []))
            .Should().ThrowExactly<ArgumentException>().WithParameterName("names");

    [Fact]
    [Trait("Req", "REQ-308")]
    public void ANullName_IsRefused() =>
        FluentActions.Invoking(() => new JobQuery(names: ["PlainJob", null!]))
            .Should().ThrowExactly<ArgumentNullException>().WithParameterName("names");

    public static TheoryData<string> UnkeptNames => new("blank", "padded", "control", "unpaired surrogate", "too long");

    [Theory]
    [MemberData(nameof(UnkeptNames))]
    [Trait("Req", "REQ-308")]
    public void ANameNoStoreKeeps_IsRefused_WithoutQuotingIt(string which)
    {
        var name = Identifier(which, NewJob.MaxNameLength);

        var refused = FluentActions.Invoking(() => new JobQuery(names: ["PlainJob", name]))
            .Should().ThrowExactly<ArgumentException>().WithParameterName("names").Which;

        refused.Message.Should().NotContain(_secret);
    }

    [Theory]
    [MemberData(nameof(UnkeptNames))]
    [Trait("Req", "REQ-308")]
    public void AQueueNoStoreKeeps_IsRefused_WithoutQuotingIt(string which)
    {
        var queue = Identifier(which, NewJob.MaxQueueLength);

        var refused = FluentActions.Invoking(() => new JobQuery(queue: queue))
            .Should().ThrowExactly<ArgumentException>().WithParameterName("queue").Which;

        refused.Message.Should().NotContain(_secret);
    }

    [Fact]
    [Trait("Req", "REQ-308")]
    public void AnEmptyQueue_IsRefused() =>
        FluentActions.Invoking(() => new JobQuery(queue: string.Empty))
            .Should().ThrowExactly<ArgumentException>().WithParameterName("queue");

    [Fact]
    [Trait("Req", "REQ-308")]
    public void ANameAndQueueOfTheLongestLengthsStoresKeep_AreAccepted()
    {
        var name = new string('n', NewJob.MaxNameLength);
        var queue = new string('q', NewJob.MaxQueueLength);

        var query = new JobQuery(names: [name], queue: queue);

        (query.Names![0], query.Queue).Should().Be((name, queue));
    }

    public static TheoryData<string> UnkeptValues => new("empty", "NUL", "unpaired high surrogate", "unpaired low surrogate", "too long");

    [Theory]
    [MemberData(nameof(UnkeptValues))]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-32")]
    public void ATagTheIndexDoesNotKeep_IsRefused_WithoutQuotingIt(string which)
    {
        var refused = FluentActions.Invoking(() => new JobQuery(tag: IndexValue(which)))
            .Should().ThrowExactly<ArgumentException>().WithParameterName("tag").Which;

        refused.Message.Should().NotContain(_secret);
    }

    [Theory]
    [MemberData(nameof(UnkeptValues))]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-32")]
    public void ACorrelationIdTheIndexDoesNotKeep_IsRefused_WithoutQuotingIt(string which)
    {
        var refused = FluentActions.Invoking(() => new JobQuery(correlationId: IndexValue(which)))
            .Should().ThrowExactly<ArgumentException>().WithParameterName("correlationId").Which;

        refused.Message.Should().NotContain(_secret);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData(" vip ")]
    [InlineData("team:billing")]
    [InlineData("j\U0001F600")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-32")]
    public void ATagOrCorrelationIdTheIndexKeeps_IsAccepted_BlankAndPaddedIncluded(string value)
    {
        var query = new JobQuery(tag: value, correlationId: value);

        (query.Tag, query.CorrelationId).Should().Be((value, value));
    }

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-32")]
    public void ATagOrCorrelationIdOfTheLongestLengthTheIndexKeeps_IsAccepted()
    {
        var value = new string('v', IJobIndex.MaxValueLength);

        var query = new JobQuery(tag: value, correlationId: value);

        (query.Tag, query.CorrelationId).Should().Be((value, value));
    }

    public static TheoryData<long, int> EmptyRanges => new()
    {
        { 0L, 0 },
        { -1L, 0 },
        { -TimeSpan.TicksPerDay, 0 },
        { 0L, 5 },
    };

    [Theory]
    [MemberData(nameof(EmptyRanges))]
    [Trait("Req", "REQ-308")]
    public void ARangeThatDoesNotStartBeforeItsEnd_IsRefused(long beforeMinusFromTicks, int fromOffsetHours)
    {
        var from = ConformanceTime.Start.ToOffset(TimeSpan.FromHours(fromOffsetHours));
        var before = ConformanceTime.Start.AddTicks(beforeMinusFromTicks);

        FluentActions.Invoking(() => new JobQuery(createdFrom: from, createdBefore: before))
            .Should().ThrowExactly<ArgumentException>().WithParameterName("createdFrom");
    }

    [Fact]
    [Trait("Req", "REQ-308")]
    public void ARangeOneTickLong_OrOpenAtEitherEnd_IsAccepted()
    {
        _ = new JobQuery(createdFrom: ConformanceTime.Start, createdBefore: ConformanceTime.Start.AddTicks(1));
        new JobQuery(createdFrom: DateTimeOffset.MaxValue).CreatedFrom.Should().Be(DateTimeOffset.MaxValue);
        new JobQuery(createdBefore: DateTimeOffset.MinValue).CreatedBefore.Should().Be(DateTimeOffset.MinValue);
    }

    private static string Identifier(string which, int maxLength) => which switch
    {
        "blank" => "   ",
        "padded" => $" {_secret}",
        "control" => $"{_secret}\u0001",
        "unpaired surrogate" => $"{_secret}\uD800",
        _ => _secret + new string('x', maxLength + 1 - _secret.Length),
    };

    private static string IndexValue(string which) => which switch
    {
        "empty" => string.Empty,
        "NUL" => $"{_secret}\0",
        "unpaired high surrogate" => $"{_secret}\uD800",
        "unpaired low surrogate" => $"\uDC00{_secret}",
        _ => _secret + new string('x', IJobIndex.MaxValueLength + 1 - _secret.Length),
    };
}
