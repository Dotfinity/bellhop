using System.Globalization;
using System.Text.RegularExpressions;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Storage;

public sealed class JobIndexTests
{
    private static readonly JobId _j1 = new("j1");
    private static readonly JobId _j2 = new("j2");
    private static readonly JobIndexPage _firstPage = new(JobIndexPage.MaxSize);
    private static readonly string[] _churnPrefixes = ["a", "s", "t"];
    private static readonly Regex _surrogateToken = new(@"\{([0-9A-F]{4})\}", RegexOptions.CultureInvariant);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-32")]
    public async Task TwoJobsAddedUnderOneIndexAndValue_AreBothReturnedAndCounted()
    {
        IJobIndex index = NewStore();

        (await index.AddAsync(_j1, "tag", "vip", Ct)).Should().BeTrue();
        (await index.AddAsync(_j2, "tag", "vip", Ct)).Should().BeTrue();

        (await index.QueryAsync("tag", "vip", _firstPage, Ct)).Should().Equal(_j1, _j2);
        (await index.CountAsync("tag", "vip", Ct)).Should().Be(2);
    }

    [Fact]
    [Trait("Req", "TECH-32")]
    public async Task JobAddedUnderAnIndexAndValue_IsNotReturnedForAnotherValueOrIndex()
    {
        IJobIndex index = NewStore();
        await index.AddAsync(_j1, "tag", "vip", Ct);

        foreach (var (name, value) in new[] { ("tag", "other"), ("correlation-id", "vip"), ("tag", "VIP"), ("Tag", "vip"), ("tag", "vip ") })
        {
            (await index.QueryAsync(name, value, _firstPage, Ct)).Should().BeEmpty($"{name}={value} was never added");
            (await index.CountAsync(name, value, Ct)).Should().Be(0);
        }
    }

    [Fact]
    [Trait("Req", "TECH-32")]
    public async Task RemovedEntry_IsNoLongerReturnedOrCounted_AndTheJobsOtherEntriesStay()
    {
        IJobIndex index = NewStore();
        await index.AddAsync(_j1, "tag", "vip", Ct);
        await index.AddAsync(_j2, "tag", "vip", Ct);
        await index.AddAsync(_j1, "tag", "eu", Ct);

        (await index.RemoveAsync(_j1, "tag", "vip", Ct)).Should().BeTrue();

        (await index.QueryAsync("tag", "vip", _firstPage, Ct)).Should().Equal(_j2);
        (await index.CountAsync("tag", "vip", Ct)).Should().Be(1);
        (await index.QueryAsync("tag", "eu", _firstPage, Ct)).Should().Equal(_j1);
    }

    [Fact]
    [Trait("Req", "TECH-32")]
    public async Task AddingAnEntryTwiceOrRemovingAMissingOne_ChangesNothing()
    {
        IJobIndex index = NewStore();

        (await index.AddAsync(_j1, "tag", "vip", Ct)).Should().BeTrue();
        (await index.AddAsync(new JobId("j1"), "tag", "vip", Ct)).Should().BeFalse();
        (await index.CountAsync("tag", "vip", Ct)).Should().Be(1);

        (await index.RemoveAsync(_j2, "tag", "vip", Ct)).Should().BeFalse();
        (await index.RemoveAsync(_j1, "tag", "other", Ct)).Should().BeFalse();
        (await index.RemoveAsync(_j1, "tag", "vip", Ct)).Should().BeTrue();
        (await index.RemoveAsync(_j1, "tag", "vip", Ct)).Should().BeFalse();
        (await index.CountAsync("tag", "vip", Ct)).Should().Be(0);
        (await index.QueryAsync("tag", "vip", _firstPage, Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-32")]
    public async Task InMemoryQuery_ReturnsIdsInAscendingOrdinalOrder_NotInsertionOrder()
    {
        IJobIndex index = NewStore();
        string[] ids = ["j9", "j10", "j-2", "j1", "a", "_", "z", "-"];
        foreach (var id in ids)
        {
            await index.AddAsync(new JobId(id), "tag", "vip", Ct);
        }

        var page = await index.QueryAsync("tag", "vip", _firstPage, Ct);

        page.Select(id => id.Value).Should().Equal(ids.Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("Req", "TECH-32")]
    public async Task Page_StartsAfterTheGivenId_EvenOneThatIsNotInTheIndex()
    {
        IJobIndex index = NewStore();
        foreach (var id in new[] { "b", "d", "f" })
        {
            await index.AddAsync(new JobId(id), "tag", "vip", Ct);
        }

        async Task<string[]> After(string? after, int size = 10) =>
            (await index.QueryAsync("tag", "vip", new JobIndexPage(size, after is null ? null : new JobId(after)), Ct))
            .Select(id => id.Value).ToArray();

        (await After(null, 2)).Should().Equal("b", "d");
        (await After("d", 2)).Should().Equal("f");
        (await After("a")).Should().Equal("b", "d", "f");
        (await After("c")).Should().Equal("d", "f");
        (await After("f")).Should().BeEmpty();
        (await After("z")).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-32")]
    public async Task PagingThroughAQuery_AfterRandomAddsAndRemoves_ReturnsEachIndexedJobOnce_AndCountAgrees()
    {
        string[] ids = ["j1", "j2", "j3", "j9", "j10", "j11", "j_1", "a", "b", "z"];
        string[] names = ["tag", "Tag", "correlation-id"];
        string[] values = ["vip", "VIP", "eu", " "];

        await RandomCases.ForAllAsync(300, async random =>
        {
            IJobIndex index = NewStore();
            var model = new HashSet<(string Id, string Index, string Value)>();

            for (var step = random.Next(60); step > 0; step--)
            {
                var entry = (random.Pick(ids), random.Pick(names), random.Pick(values));
                if (random.Next(3) == 0)
                {
                    (await index.RemoveAsync(new JobId(entry.Item1), entry.Item2, entry.Item3, Ct)).Should().Be(model.Remove(entry));
                }
                else
                {
                    (await index.AddAsync(new JobId(entry.Item1), entry.Item2, entry.Item3, Ct)).Should().Be(model.Add(entry));
                }
            }

            foreach (var name in names)
            {
                foreach (var value in values)
                {
                    var expected = model.Where(e => e.Index == name && e.Value == value)
                        .Select(e => e.Id).Order(StringComparer.Ordinal).ToList();

                    var read = await ReadAllPages(index, name, value, random.Next(1, 4));

                    read.Should().Equal(expected, $"paging {name}={value}");
                    (await index.CountAsync(name, value, Ct)).Should().Be(read.Count);
                }
            }
        });
    }

    [Fact]
    [Trait("Req", "TECH-32")]
    public async Task PagingWhileOtherEntriesChange_ReturnsEveryEntryPresentThroughoutExactlyOnce()
    {
        await RandomCases.ForAllAsync(100, async random =>
        {
            IJobIndex index = NewStore();
            var stable = Enumerable.Range(0, 20).Select(i => $"s{i:D2}").ToList();
            foreach (var id in stable)
            {
                await index.AddAsync(new JobId(id), "tag", "vip", Ct);
            }

            var read = new List<string>();
            JobId? after = null;
            while (true)
            {
                var page = await index.QueryAsync("tag", "vip", new JobIndexPage(3, after), Ct);
                ShouldStartAfter(page, after);
                read.AddRange(page.Select(id => id.Value));
                if (page.Count < 3)
                {
                    break;
                }

                after = page[^1];
                var churn = new JobId($"{random.Pick(_churnPrefixes)}{random.Next(30):D2}x");
                await (random.Chance()
                    ? index.AddAsync(churn, "tag", "vip", Ct)
                    : index.RemoveAsync(churn, "tag", "vip", Ct));
            }

            read.Where(stable.Contains).Should().Equal(stable);
            read.Should().OnlyHaveUniqueItems();
        });
    }

    [Fact]
    [Trait("Req", "TECH-32")]
    public async Task ReturnedPage_IsASnapshot_ThatLaterChangesDoNotAlter()
    {
        IJobIndex index = NewStore();
        await index.AddAsync(_j1, "tag", "vip", Ct);

        var page = await index.QueryAsync("tag", "vip", _firstPage, Ct);
        await index.AddAsync(_j2, "tag", "vip", Ct);
        await index.RemoveAsync(_j1, "tag", "vip", Ct);

        page.Should().Equal(_j1);
    }

    [Fact]
    [Trait("Req", "TECH-32")]
    public async Task ConcurrentAddsOfOneEntry_AddItOnce_AndOfDistinctEntries_AddEveryOne()
    {
        IJobIndex index = NewStore();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var racing = Enumerable.Range(0, 16).Select(_ => Task.Run(
            async () =>
            {
                await start.Task;
                return await index.AddAsync(_j1, "tag", "vip", Ct);
            },
            Ct)).ToList();
        start.SetResult();
        var sameEntry = await Task.WhenAll(racing);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(
            async () =>
            {
                for (var n = 0; n < 50; n++)
                {
                    await index.AddAsync(new JobId($"t{i}-{n}"), "tag", "many", Ct);
                    await index.QueryAsync("tag", "many", new JobIndexPage(10), Ct);
                }
            },
            Ct)));

        sameEntry.Count(added => added).Should().Be(1);
        (await index.CountAsync("tag", "vip", Ct)).Should().Be(1);
        (await index.CountAsync("tag", "many", Ct)).Should().Be(16 * 50);
        (await ReadAllPages(index, "tag", "many", JobIndexPage.MaxSize)).Should().HaveCount(16 * 50).And.OnlyHaveUniqueItems();
    }

    [Theory]
    [Trait("Req", "TECH-32")]
    [InlineData("", "vip")]
    [InlineData(" ", "vip")]
    [InlineData("tag", "")]
    [InlineData("t\0g", "vip")]
    [InlineData("tag", "v\0p")]
    [InlineData("tag", "{D800}")]
    [InlineData("tag", "{DC00}x")]
    [InlineData("{D83D}tag", "vip")]
    public async Task EntryThatBreaksTheArgumentRules_IsRejectedByEveryCall_AndChangesNothing(string name, string value)
    {
        (name, value) = (WithSurrogates(name), WithSurrogates(value));
        IJobIndex index = NewStore();
        await index.AddAsync(_j1, "tag", "vip", Ct);

        await Rejected(() => index.AddAsync(_j2, name, value, Ct));
        await Rejected(() => index.RemoveAsync(_j1, name, value, Ct));
        await Rejected(() => index.QueryAsync(name, value, _firstPage, Ct));
        await Rejected(() => index.CountAsync(name, value, Ct));

        (await index.QueryAsync("tag", "vip", _firstPage, Ct)).Should().Equal(_j1);
    }

    [Fact]
    [Trait("Req", "TECH-32")]
    public async Task OverlongIndexOrValue_IsRejected_AndTheLongestAllowedIsKept()
    {
        IJobIndex index = NewStore();
        var longestName = new string('i', IJobIndex.MaxIndexLength);
        var longestValue = new string('v', IJobIndex.MaxValueLength - 2) + "\U0001F600";

        await Rejected(() => index.AddAsync(_j1, longestName + "i", "vip", Ct));
        await Rejected(() => index.AddAsync(_j1, "tag", longestValue + "v", Ct));

        (await index.AddAsync(_j1, longestName, longestValue, Ct)).Should().BeTrue();
        (await index.AddAsync(_j1, "tag", " ", Ct)).Should().BeTrue();
        (await index.QueryAsync(longestName, longestValue, _firstPage, Ct)).Should().Equal(_j1);
    }

    [Fact]
    [Trait("Req", "TECH-32")]
    public async Task NullArgument_IsRejected()
    {
        IJobIndex index = NewStore();

        await FluentActions.Awaiting(() => index.AddAsync(null!, "tag", "vip", Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => index.RemoveAsync(null!, "tag", "vip", Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => index.AddAsync(_j1, null!, "vip", Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => index.AddAsync(_j1, "tag", null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => index.QueryAsync("tag", "vip", null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    [Trait("Req", "TECH-32")]
    public async Task CancelledCall_ThrowsAndChangesNothing()
    {
        IJobIndex index = NewStore();
        await index.AddAsync(_j1, "tag", "vip", Ct);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => index.AddAsync(_j2, "tag", "vip", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => index.RemoveAsync(_j1, "tag", "vip", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => index.QueryAsync("tag", "vip", _firstPage, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => index.CountAsync("tag", "vip", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await index.QueryAsync("tag", "vip", _firstPage, Ct)).Should().Equal(_j1);
    }

    [Theory]
    [Trait("Req", "TECH-32")]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(JobIndexPage.MaxSize + 1)]
    public void PageSizeOutsideOneToMax_IsRejected(int size) =>
        FluentActions.Invoking(() => new JobIndexPage(size)).Should().Throw<ArgumentOutOfRangeException>();

    [Theory]
    [Trait("Req", "TECH-32")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("j\0")]
    [InlineData("{DBFF}")]
    public void UnstorableJobId_IsRejected(string value) =>
        FluentActions.Invoking(() => new JobId(WithSurrogates(value))).Should().Throw<ArgumentException>();

    /// <summary>
    /// Ids have no upper case, so a case-insensitive collation cannot take two for one, and they need no escaping in a
    /// URL, a key or HTML.
    /// </summary>
    [Theory]
    [Trait("Req", "TECH-32")]
    [InlineData("J1")]
    [InlineData("jA")]
    [InlineData("j:1")]
    [InlineData("j/1")]
    [InlineData("j.1")]
    [InlineData("j~1")]
    [InlineData("j<1")]
    [InlineData("j%1")]
    [InlineData("j 1")]
    [InlineData("j\t1")]
    [InlineData("j\u007F")]
    [InlineData("\u00E9")]
    [InlineData("\uFF41")]
    [InlineData("j\U0001F600")]
    [InlineData("j\u0131")]
    [InlineData("j\u212A")]
    [InlineData("j\u0660")]
    public void JobIdOutsideTheAllowedCharacters_IsRejected(string value) =>
        FluentActions.Invoking(() => new JobId(value)).Should().Throw<ArgumentException>();

    [Fact]
    [Trait("Req", "TECH-32")]
    public void EveryAllowedCharacter_IsAcceptedInAJobId_AndNoOtherAsciiCharacter()
    {
        const string allowed = "-0123456789_abcdefghijklmnopqrstuvwxyz";
        for (var c = '\0'; c <= '\u007F'; c++)
        {
            var id = $"j{c}";
            if (allowed.Contains(c, StringComparison.Ordinal))
            {
                new JobId(id).Value.Should().Be(id);
            }
            else
            {
                FluentActions.Invoking(() => new JobId(id)).Should().Throw<ArgumentException>($"U+{(int)c:X4} is not allowed");
            }
        }
    }

    [Fact]
    [Trait("Req", "TECH-32")]
    public void JobIds_AreEqualByValue_AndAreAtMostMaxLength()
    {
        new JobId("j1").Should().Be(new JobId("j1"));
        new JobId("j1").Should().NotBe(new JobId("j2"));
        (new JobId("j1") == new JobId("j1")).Should().BeTrue();
        new JobId("-").Value.Should().Be("-");
        new JobId("_").Value.Should().Be("_");
        new JobId("0").Value.Should().Be("0");
        new JobId("j1").ToString().Should().Be("j1");
        new JobId(new string('x', JobId.MaxLength)).Value.Should().HaveLength(JobId.MaxLength);
        FluentActions.Invoking(() => new JobId(new string('x', JobId.MaxLength + 1))).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new JobId(null!)).Should().Throw<ArgumentNullException>();
    }

    private static InMemoryJobStore NewStore() => new(new FakeTimeProvider());

    private static async Task<List<string>> ReadAllPages(IJobIndex index, string name, string value, int size)
    {
        var read = new List<string>();
        JobId? after = null;
        IReadOnlyList<JobId> page;
        do
        {
            page = await index.QueryAsync(name, value, new JobIndexPage(size, after), Ct);
            page.Count.Should().BeLessThanOrEqualTo(size);
            ShouldStartAfter(page, after);
            read.AddRange(page.Select(id => id.Value));
            after = page.Count > 0 ? page[^1] : after;
        }
        while (page.Count == size);

        read.Should().OnlyHaveUniqueItems();
        return read;
    }

    /// <summary>
    /// Fails a page that repeats its cursor, which would otherwise page forever. It compares ordinally, which is the
    /// in-memory store's order; a store with another order needs its own comparison.
    /// </summary>
    private static void ShouldStartAfter(IReadOnlyList<JobId> page, JobId? after)
    {
        if (after is not null && page.Count > 0)
        {
            string.CompareOrdinal(page[0].Value, after.Value).Should().BePositive($"the page after {after} starts with {page[0]}");
        }
    }

    /// <summary>Attribute arguments are stored as UTF-8, which cannot carry a lone surrogate, so data writes {D800}.</summary>
    private static string WithSurrogates(string text) =>
        _surrogateToken.Replace(
            text,
            m => ((char)int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());

    private static Task Rejected(Func<Task> call) => FluentActions.Awaiting(call).Should().ThrowAsync<ArgumentException>();
}
