using System.Collections.Immutable;
using Bellhop.Dashboard.Endpoints;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// A keyset-paged list's query: no after is the first page, an after that is a key of the list is the page after it,
/// and a query the list does not take or an after that is no key of it is refused, naming why without quoting it.
/// </summary>
public sealed class DashboardPagingTests
{
    private static readonly ImmutableArray<string> _parameters = ["after"];

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("?after=")]
    [Trait("Req", "NFR-16")]
    public void NoAfter_IsTheFirstPage(string? query)
    {
        Find(query, out var after).Should().BeNull();

        after.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "NFR-16")]
    public void AnAfterThatIsAKey_IsThePageAfterIt()
    {
        Find("?after=b", out var after).Should().BeNull();

        after.Should().Be("b");
    }

    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "TECH-92")]
    public void AnAfterThatIsNoKey_IsRefused_NamingWhatItMustBe_AndWhy()
    {
        Find("?after=no-key", out _).Should().Be("The query parameter after is not a widget name. It has a dash.");
    }

    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "TECH-92")]
    public void AParameterTheListDoesNotTake_IsRefused_BeforeAfterIsRead()
    {
        Find("?after=no-key&page=2", out var after).Should().Be(
            "The query has a parameter the widgets list does not take; it takes only after.");

        after.Should().BeNull();
    }

    private static string? Find(string? query, out string? after) =>
        DashboardPaging.FindAfterProblem(
            query,
            _parameters,
            "the widgets list",
            "a widget name",
            static key => key.Contains('-', StringComparison.Ordinal) ? "It has a dash." : null,
            out after);
}
