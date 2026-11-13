using Bellhop.Scheduling;

namespace Bellhop.PostgreSql.Tests;

/// <summary>Recurring jobs on the PostgreSQL store: one per name, and every write a compare-and-set on the version read.</summary>
public sealed class RecurringStoreTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RecurringJobRecord Job(string name = "weekly-report") => new()
    {
        Name = name,
        Origin = RecurringJobOrigin.Code,
        JobName = "plain-job",
        Schedule = "0 * * * *",
        DefinitionHash = "h1",
        NextRunAt = new DateTimeOffset(2026, 11, 13, 10, 0, 0, TimeSpan.Zero),
    };

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "REQ-202")]
    public async Task Add_KeepsEveryField_GivesANewVersion_AndRefusesANameAlreadyStored()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var full = new RecurringJobRecord
        {
            Name = "nightly",
            Origin = RecurringJobOrigin.Runtime,
            State = RecurringJobState.Orphaned,
            StateBeforeOrphan = RecurringJobState.Paused,
            JobName = "send-digest",
            Schedule = "30 2 * * *",
            TimeMode = TimeMode.Local,
            TimeZone = "Europe/Sofia",
            MisfirePolicy = MisfirePolicy.RunAll,
            OverlapPolicy = OverlapPolicy.CancelPrevious,
            OrphanPolicy = OrphanPolicy.Delete,
            AllowRuntimeOverride = true,
            Payload = "{\"To\":\"ops\"}",
            DefinitionHash = "h7",
            NextRunAt = new DateTimeOffset(2026, 11, 14, 2, 30, 0, TimeSpan.FromHours(2)).AddTicks(1230),
            Version = 999,
        };

        (await store.AddRecurringJobAsync(full, Ct)).Should().BeTrue();
        (await store.AddRecurringJobAsync(Job(), Ct)).Should().BeTrue();
        (await store.AddRecurringJobAsync(Job("nightly") with { Origin = RecurringJobOrigin.Code }, Ct)).Should().BeFalse("a job of any origin has that name");

        var jobs = await store.GetRecurringJobsAsync(Ct);
        jobs.Select(j => j.Name).Should().Equal("nightly", "weekly-report");
        jobs[0].Should().BeEquivalentTo(
            full with { NextRunAt = full.NextRunAt!.Value.ToUniversalTime(), Version = jobs[0].Version },
            "every field is kept, the time with a zero offset");
        jobs[0].Version.Should().NotBe(999, "the store gives the version").And.NotBe(jobs[1].Version);
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "INV-200")]
    public async Task Write_LandsOnlyFromTheCurrentVersion_AndNeverBringsBackARemovedJob()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await store.AddRecurringJobAsync(Job(), Ct);
        var read = (await store.GetRecurringJobsAsync(Ct)).Single();

        (await store.ReplaceRecurringJobAsync(read, read with { State = RecurringJobState.Paused }, Ct)).Should().BeTrue();
        var current = (await store.GetRecurringJobsAsync(Ct)).Single();
        (await store.ReplaceRecurringJobAsync(read, read with { Schedule = "30 * * * *" }, Ct)).Should().BeFalse("the job changed since it was read");
        (await store.ReplaceRecurringJobAsync(read, null, Ct)).Should().BeFalse();

        current.State.Should().Be(RecurringJobState.Paused);
        current.Version.Should().NotBe(read.Version, "a write gives the job a new version");
        (await store.ReplaceRecurringJobAsync(current, null, Ct)).Should().BeTrue();
        (await store.ReplaceRecurringJobAsync(current, current with { State = RecurringJobState.Active }, Ct)).Should().BeFalse();
        (await store.GetRecurringJobsAsync(Ct)).Should().BeEmpty("a write from a read of a removed job never brings it back");
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "INV-200")]
    public async Task ManyWritesFromTheSameReadAtOnce_ExactlyOneLands_AndManyAddsOfOneName_StoreOne()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        var adds = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() => store.AddRecurringJobAsync(Job() with { DefinitionHash = $"h{i}" }, Ct), Ct)));
        var read = (await store.GetRecurringJobsAsync(Ct)).Single();
        var writes = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() => store.ReplaceRecurringJobAsync(read, read with { Schedule = $"{i} * * * *" }, Ct), Ct)));

        adds.Count(added => added).Should().Be(1);
        writes.Count(landed => landed).Should().Be(1);
        (await store.GetRecurringJobsAsync(Ct)).Single().Schedule.Should().Be($"{Array.IndexOf(writes, true)} * * * *");
    }
}
