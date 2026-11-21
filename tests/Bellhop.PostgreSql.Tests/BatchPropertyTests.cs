namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// Random runs of batches mixed with every way a job's state changes on the PostgreSQL store, each on a database of its
/// own and checked after every step against the same rules as the in-memory store's runs, see
/// <see cref="BatchPropertyRun"/>: fewer and shorter runs, since each step reads every job back from the database.
/// </summary>
public sealed class BatchPropertyTests(PostgresServer server)
{
    [Fact]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "SCN-114")]
    [Trait("Req", "SCN-119")]
    [Trait("Req", "LIV-102")]
    [Trait("Req", "TECH-37")]
    public async Task AfterEveryStepOfARandomRun_EachBatchMovesOnlyByItsMembers_EachContinuationIsReleasedOnce_AndNothingAwaitsWhatIsGone()
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);

        await RandomCases.ForAllAsync(10, async random =>
        {
            await using var s = await PostgresContinuationStore.CreateAsync(server);
            await new BatchPropertyRun(s, random, seen).RunAsync(60);
        });

        TestContext.Current.TestOutputHelper?.WriteLine(string.Join(", ", seen.OrderBy(p => p.Key, StringComparer.Ordinal)));
        foreach (var what in BatchPropertyRun.Moves)
        {
            seen.GetValueOrDefault(what).Should().BePositive(
                "the runs exercise \"{0}\" at least once; they saw {1}", what, string.Join(", ", seen.OrderBy(p => p.Key, StringComparer.Ordinal)));
        }
    }
}
