using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The criteria a job query and a dead-letter query share: each refuses the same filters with the same message and
/// parameter name, checking the names, then the queue, then the tag, then the time range.
/// </summary>
public sealed class JobFilterRulesTests
{
    private static readonly DateTimeOffset _at = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static TheoryData<string> Queries => new(nameof(JobQuery), nameof(DeadLetterQuery));

    [Theory]
    [MemberData(nameof(Queries))]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-142")]
    public void EachSharedCriterion_IsRefusedTheSameWay_ByBothQueries(string query)
    {
        Refusal(query, names: []).Should().Match<ArgumentException>(e =>
            e.ParamName == "names" && e.Message.StartsWith("The names are empty, so no job could match; pass null for any name."));
        Refusal(query, names: [" padded"]).Should().Match<ArgumentException>(e =>
            e.ParamName == "names" && e.Message.StartsWith("A name is not one every store keeps. "));
        Refusal(query, queue: string.Empty).Should().Match<ArgumentException>(e =>
            e.ParamName == "queue" && e.Message.StartsWith("The queue is not one every store keeps. "));
        Refusal(query, tag: "a\0b").Should().Match<ArgumentException>(e =>
            e.ParamName == "tag" && e.Message.StartsWith("The tag is not a value the index keeps. "));
        Refusal(query, from: _at, before: _at).Message.Should().StartWith(
            "The time range starts at 2026-01-01T00:00:00.0000000+00:00, which is not earlier than its end");
    }

    [Theory]
    [MemberData(nameof(Queries))]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-142")]
    public void SeveralCriteriaRefused_ReportTheNamesFirst_ThenTheQueue_ThenTheTag_ThenTheRange(string query)
    {
        Refusal(query, names: [], queue: string.Empty, tag: "a\0b", from: _at, before: _at).ParamName.Should().Be("names");
        Refusal(query, queue: string.Empty, tag: "a\0b", from: _at, before: _at).ParamName.Should().Be("queue");
        Refusal(query, tag: "a\0b", from: _at, before: _at).ParamName.Should().Be("tag");
        Refusal(query, from: _at, before: _at).ParamName.Should().EndWith("From");
    }

    private static ArgumentException Refusal(
        string query,
        string[]? names = null,
        string? queue = null,
        string? tag = null,
        DateTimeOffset? from = null,
        DateTimeOffset? before = null)
    {
        Action create = query == nameof(JobQuery)
            ? () => _ = new JobQuery(names: names, queue: queue, tag: tag, createdFrom: from, createdBefore: before)
            : () => _ = new DeadLetterQuery(names, queue, tag, from, before);
        return create.Should().ThrowExactly<ArgumentException>().Which;
    }
}
