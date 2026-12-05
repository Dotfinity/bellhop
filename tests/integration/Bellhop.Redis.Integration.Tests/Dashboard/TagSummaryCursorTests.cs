using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests.Dashboard;

/// <summary>
/// The Redis store's tag summary cursor, the decimal score of a page's last tag in the namespace's <c>tags</c> set: a
/// cursor that is not one is refused before anything is read, without quoting it, as it may be any text a caller sends.
/// </summary>
public sealed class TagSummaryCursorTests(RedisServer server) : RedisTest(server)
{
    public static TheoryData<string> NotScores => new("vip", "-1", "+1", "1.5", "1e3", "0x1F", ((char)0xFF11).ToString(), "99999999999999999999", "secret-token-7f3a");

    [Theory]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "TECH-56")]
    [MemberData(nameof(NotScores))]
    public async Task ACursorThatIsNotADecimalScore_IsRefusedWithArgumentException_ThatDoesNotQuoteIt(string cursor)
    {
        var store = Scope.CreateStore();
        await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", tags: ["billing"]), "client", Ct);

        var refused = (await FluentActions.Awaiting(() => store.GetTagSummariesAsync(new TagSummaryPage(10, cursor), Ct))
            .Should().ThrowExactlyAsync<ArgumentException>()).Which;

        refused.ParamName.Should().Be("page");
        refused.Message.Should().NotContain(cursor, "the cursor is the caller's text");
    }

    [Fact]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "TECH-56")]
    public async Task ACursorOfAScore_PagesFromTheTagAfterIt_WhetherOrNotATagHasThatScore()
    {
        var store = Scope.CreateStore();
        await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", tags: ["alpha", "beta", "gamma"]), "client", Ct);

        var first = await store.GetTagSummariesAsync(new TagSummaryPage(1), Ct);

        first.Tags.Select(t => t.Tag).Should().Equal("alpha");
        first.Next.Should().Be("1", "the cursor is the last tag's score");
        (await store.GetTagSummariesAsync(new TagSummaryPage(10, "0"), Ct)).Tags.Select(t => t.Tag).Should().Equal("alpha", "beta", "gamma");
        (await store.GetTagSummariesAsync(new TagSummaryPage(10, "002"), Ct)).Tags.Select(t => t.Tag).Should().Equal("gamma");
        var last = await store.GetTagSummariesAsync(new TagSummaryPage(10, "3"), Ct);
        (last.Tags.Count, last.Next).Should().Be((0, (string?)null), "no tag follows the last");
        (await store.GetTagSummariesAsync(new TagSummaryPage(10, long.MaxValue.ToString(CultureInfo.InvariantCulture)), Ct)).Tags.Should().BeEmpty();
    }
}
