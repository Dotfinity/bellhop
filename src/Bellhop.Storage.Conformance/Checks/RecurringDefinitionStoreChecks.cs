using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// A recurring job's validity window, its configuration origin and its maxima, persisted with its definition, checked the
/// same way on every store: each store's tests call these with a store of its own, empty and with its schema in place.
/// </summary>
internal static class RecurringDefinitionStoreChecks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task TheWindowAndTheConfigurationOrigin_AreKeptByAdd_AndReadBackByEveryReadAsync(IJobStore store)
    {
        var now = await WholeSecondNowAsync(store);
        var windowed = Job("configured-promo", now) with
        {
            ActiveFrom = now.AddDays(-1).ToOffset(TimeSpan.FromHours(2)),
            ActiveUntil = now.AddDays(30).ToOffset(TimeSpan.FromHours(-5)),
        };
        var fromOnly = Job("from-only", now) with { ActiveFrom = now.AddHours(-3) };
        var untilOnly = Job("until-only", now) with { ActiveUntil = now.AddDays(2) };
        var unbounded = Job("unbounded", now);

        var written = new Dictionary<string, RecurringJobRecord>(StringComparer.Ordinal);
        foreach (var job in new[] { windowed, fromOnly, untilOnly, unbounded })
        {
            var added = await store.WriteRecurringJobAsync(RecurringJobWrite.Add(job), RecurringWrites.Node, Ct);
            added.Should().NotBeNull(job.Name);
            (added!.Occurrences.Count, added.Miss).Should().Be((0, null), "an add only stores the job");
            written.Add(job.Name, added.Written!);
        }

        var all = await store.GetRecurringJobsAsync(Ct);
        var due = await store.GetDueRecurringJobsAsync(10, Ct);
        foreach (var job in new[] { windowed, fromOnly, untilOnly, unbounded })
        {
            var expected = AsStored(job);
            all.Single(j => j.Name == job.Name).Should().BeEquivalentTo(expected, o => o.Excluding(j => j.Version), "{0}, read with every job", job.Name);
            all.Single(j => j.Name == job.Name).Should().Be(written[job.Name], "the add answers {0} as stored, version included", job.Name);
            due.Single(j => j.Name == job.Name).Should().BeEquivalentTo(expected, o => o.Excluding(j => j.Version), "{0}, read as due", job.Name);
        }

        var read = all.Single(j => j.Name == windowed.Name);
        (read.Origin, read.DefinitionHash).Should().Be((RecurringJobOrigin.Configuration, "configuration:5f1e"));
        (read.ActiveFrom!.Value.UtcTicks, read.ActiveUntil!.Value.UtcTicks).Should().Be((windowed.ActiveFrom!.Value.UtcTicks, windowed.ActiveUntil!.Value.UtcTicks));
    }

    public static async Task TheWindow_SurvivesATriggerWrite_AndAWriteChangesOrClearsItAsync(IJobStore store)
    {
        var now = await WholeSecondNowAsync(store);
        var job = Job("configured-promo", now) with { ActiveFrom = now.AddDays(-1), ActiveUntil = now.AddDays(1) };
        await store.AddRecurringJobAsync(job, Ct);
        var read = await ReadAsync(store, job.Name);

        var triggered = await store.WriteRecurringJobAsync(
            RecurringJobWrite.Trigger(
                read,
                now.AddHours(1),
                null,
                [new NewOccurrence(job.Name, new NewJob("plain-job", "{}", "default"), OverlapPolicy.Allow, scheduledFor: read.NextRunAt)],
                null),
            RecurringWrites.Node,
            Ct);

        triggered.Should().NotBeNull("the job did not change since it was read");
        var afterTrigger = await ReadAsync(store, job.Name);
        afterTrigger.Should().BeEquivalentTo(AsStored(job) with { NextRunAt = now.AddHours(1) }, o => o.Excluding(j => j.Version), "a trigger moves only the next run");
        (await store.GetDueRecurringJobsAsync(10, Ct)).Should().BeEmpty();

        (await store.ReplaceRecurringAsync(afterTrigger, afterTrigger with { ActiveFrom = null, ActiveUntil = now.AddDays(3) }, Ct)).Should().BeTrue();
        var narrowed = await ReadAsync(store, job.Name);
        (narrowed.ActiveFrom, narrowed.ActiveUntil).Should().Be(((DateTimeOffset?)null, (DateTimeOffset?)now.AddDays(3)));

        (await store.ReplaceRecurringAsync(narrowed, narrowed with { ActiveUntil = null, NextRunAt = now.AddMinutes(-1) }, Ct)).Should().BeTrue();
        var cleared = await ReadAsync(store, job.Name);
        (cleared.ActiveFrom, cleared.ActiveUntil).Should().Be(((DateTimeOffset?)null, (DateTimeOffset?)null));
        (await store.GetDueRecurringJobsAsync(10, Ct)).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(cleared, o => o.Excluding(j => j.Version), "the due read reads the window as the full read does");
    }

    public static async Task ARecordWithABadWindow_IsRefusedByAddAndByWrite_AndNothingIsStoredAsync(IJobStore store)
    {
        var now = await WholeSecondNowAsync(store);
        var good = Job("configured-promo", now) with { ActiveFrom = now, ActiveUntil = now.AddDays(1) };
        await store.AddRecurringJobAsync(good, Ct);
        var read = await ReadAsync(store, good.Name);
        RecurringJobRecord[] bad =
        [
            good with { Name = "bad-from", ActiveFrom = now.AddMilliseconds(500) },
            good with { Name = "bad-until", ActiveUntil = now.AddTicks(10) },
            good with { Name = "backwards", ActiveFrom = now.AddDays(1), ActiveUntil = now },
        ];

        foreach (var job in bad)
        {
            var add = () => store.AddRecurringJobAsync(job, Ct);
            (await add.Should().ThrowAsync<ArgumentException>(job.Name)).Which.Message.Should().Contain($"\"{job.Name}\" cannot be stored");
            var write = () => store.ReplaceRecurringAsync(read, job with { Name = read.Name }, Ct);
            (await write.Should().ThrowAsync<ArgumentException>(job.Name)).Which.Message.Should().Contain("cannot be stored");
        }

        (await store.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Which.Should().Be(read, "nothing refused was stored");
    }

    public static async Task TheMaxima_AreKeptByAddAndByReplaceAsync(IJobStore store, int maxQueued, int maxRunAll)
    {
        var job = Job("queued-report", await WholeSecondNowAsync(store)) with
        {
            OverlapPolicy = OverlapPolicy.Queue,
            MaxQueuedOccurrences = maxQueued,
            MisfirePolicy = MisfirePolicy.RunAll,
            MaxRunAllOccurrences = maxRunAll,
        };

        (await store.AddRecurringJobAsync(job, Ct)).Should().BeTrue();

        var read = await ReadAsync(store, job.Name);
        (read.MaxQueuedOccurrences, read.MaxRunAllOccurrences).Should().Be((maxQueued, maxRunAll));
        var raised = read with { MaxQueuedOccurrences = maxQueued + 1, MaxRunAllOccurrences = maxRunAll + 2 };
        (await store.ReplaceRecurringAsync(read, raised, Ct)).Should().BeTrue();
        (await ReadAsync(store, job.Name)).Should().BeEquivalentTo(raised, o => o.Excluding(j => j.Version), "a replace changes the maxima and nothing else");
    }

    /// <summary>The store's time, to the whole second, so every store keeps it exactly.</summary>
    private static async Task<DateTimeOffset> WholeSecondNowAsync(IJobStore store)
    {
        var now = await store.GetUtcNowAsync(Ct);
        return new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
    }

    private static async Task<RecurringJobRecord> ReadAsync(IJobStore store, string name) =>
        (await store.GetRecurringJobsAsync(Ct)).Single(j => j.Name == name);

    /// <summary>An Active configuration-defined job, due a minute ago.</summary>
    private static RecurringJobRecord Job(string name, DateTimeOffset now) => new()
    {
        Name = name,
        Origin = RecurringJobOrigin.Configuration,
        JobName = "plain-job",
        Schedule = "0 * * * *",
        MisfirePolicy = MisfirePolicy.Skip,
        OrphanPolicy = OrphanPolicy.Delete,
        AllowRuntimeOverride = true,
        Payload = "{\"To\":\"ops\",\"Count\":1}",
        DefinitionHash = "configuration:5f1e",
        NextRunAt = now.AddMinutes(-1),
    };

    /// <summary>The job as a store gives it back: its instants with a zero offset.</summary>
    private static RecurringJobRecord AsStored(RecurringJobRecord job) => job with
    {
        ActiveFrom = job.ActiveFrom?.ToUniversalTime(),
        ActiveUntil = job.ActiveUntil?.ToUniversalTime(),
        NextRunAt = job.NextRunAt?.ToUniversalTime(),
    };
}
