using System.Net;
using System.Text.Json;
using Bellhop.Dashboard.Tests.TestSupport;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Dashboard;

/// <summary>
/// The dashboard's actions racing other writers on one PostgreSQL database: an edit or a pause from the JSON API against
/// a scheduled trigger on a worker node of its own, and two bulk requeues at once. A session of the test's own holds
/// the row the writers need, so both have read it, or its page, before either writes; letting it go lets the first
/// writer land, and the second must then read again and decide anew.
/// </summary>
public sealed class DashboardOperateRaceTests(PostgresServer server)
{
    private const string _raced = "raced-export";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, bool> Races => new()
    {
        { "edit", true },
        { "edit", false },
        { "pause", true },
        { "pause", false },
    };

    [Theory]
    [MemberData(nameof(Races))]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "INV-212")]
    [Trait("Req", "INV-203")]
    [Trait("Req", "TECH-37")]
    public async Task AnActionRacingAScheduledTriggerOnAnotherNode_LosesNoWrite_AndNoDueInstantGetsTwoOccurrences(string action, bool actionFirst)
    {
        await using var api = await PostgresOperateApi.StartAsync(server);
        await api.Manager.AddAsync(_raced, "0 * * * *", new SendWelcomeEmail("raced@example.com"), ct: Ct);
        var worker = await api.StartWorkerAsync(claims: false);
        await worker.RunTriggersAsync();
        await OperateApiChecks.MakeDueAsync(api, _raced);
        var due = (await OperateApiChecks.StoredAsync(api, _raced)).NextRunAt!.Value;
        var body = action == "edit"
            ? OperateApiChecks.Body(("name", _raced), ("schedule", "0 8 * * *"), ("timeMode", "utc"))
            : OperateApiChecks.Body(("name", _raced));
        var now = await api.Store.GetUtcNowAsync(Ct);

        Task<(HttpStatusCode Status, string? MediaType, string Body)>? acting = null;
        await using (var holder = await HoldAsync(api.Db, $"UPDATE bellhop.recurring_jobs SET name = name WHERE name = '{_raced}'"))
        {
            // The trigger's pass runs on the thread that moves the worker's clock, so not on the test's.
            void Act() => acting = api.PostAsync("recurring/" + action, body);
            void Trigger() => _ = Task.Run(() => worker.Clock.Advance(worker.PollInterval), Ct);
            if (actionFirst)
            {
                Act();
            }
            else
            {
                Trigger();
            }

            await WaitersAsync(api.Db, 1);
            if (actionFirst)
            {
                Trigger();
            }
            else
            {
                Act();
            }

            await WaitersAsync(api.Db, 2);
            await holder.CommitAsync(Ct);
        }

        var (status, _, text) = await acting!.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        status.Should().Be(HttpStatusCode.OK, text);
        JsonDocument.Parse(text).RootElement.GetProperty("changed").GetBoolean().Should().BeTrue("the action's change is made whichever write landed first");
        await worker.RunTriggersAsync();

        var stored = await OperateApiChecks.StoredAsync(api, _raced);
        if (action == "edit")
        {
            (stored.Schedule, stored.NextRunAt).Should().Be(
                ("0 8 * * *", (DateTimeOffset?)OperateApiChecks.NextDaily(now, TimeZoneInfo.Utc, new TimeSpan(8, 0, 0))), "the edit is not lost (INV-212)");
        }
        else
        {
            stored.State.Should().Be(RecurringJobState.Paused, "the pause is not lost (INV-212)");
        }

        worker.Logged("RecurringWriteLost").Any(e => Equals(e.Value("Write"), "trigger"))
            .Should().Be(actionFirst, "the trigger's compare-and-set loses exactly when the action's write landed first");
        var occurrences = await api.Store.AllOccurrencesAsync(_raced, Ct);
        occurrences.GroupBy(o => o.ScheduledFor).Should().OnlyContain(g => g.Count() == 1, "no due instant gets two occurrences (INV-203)");
        occurrences.Select(o => o.ScheduledFor).Should().Equal(
            actionFirst ? [] : [due],
            actionFirst
                ? "the trigger lost, read the job again and found it no longer due"
                : "the trigger landed first, and the action, losing, read the job again and made its change over it");
    }

    [Fact]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "TECH-37")]
    public async Task TwoBulkRequeuesAtOnce_RequeueEachJobOnce_AndTheRunThatComesSecondCountsItAsStateChanged()
    {
        const int Count = 20;
        await using var api = await PostgresOperateApi.StartAsync(server);
        var ids = new List<JobId>();
        for (var i = 0; i < Count; i++)
        {
            ids.Add(await OperateApiChecks.DeadLetterAsync(api, "report", "default"));
        }

        var body = OperateApiChecks.Body(("name", "report"));
        Task<(HttpStatusCode Status, string? MediaType, string Body)>[] runs;
        await using (var holder = await HoldAsync(api.Db, $"UPDATE bellhop.jobs SET priority = priority WHERE id = {PostgresJobs.Number(ids[0])}"))
        {
            // Both read the one page of matches, then wait for the first job's row.
            runs = [api.PostAsync("dead-letters/requeue", body), api.PostAsync("dead-letters/requeue", body)];
            await WaitersAsync(api.Db, 2);

            await holder.CommitAsync(Ct);
        }

        var results = new List<(int Requeued, int StateChanged, int KeyHeld)>();
        foreach (var run in runs)
        {
            var (status, _, text) = await run.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            status.Should().Be(HttpStatusCode.OK, text);
            var json = JsonDocument.Parse(text).RootElement;
            results.Add((json.GetProperty("requeued").GetInt32(), json.GetProperty("skippedStateChanged").GetInt32(), json.GetProperty("skippedKeyHeld").GetInt32()));
        }

        results.Sum(r => r.Requeued).Should().Be(Count, "each job is requeued once");
        results.Should().OnlyContain(r => r.Requeued + r.StateChanged == Count && r.KeyHeld == 0,
            "each run saw every job; one it did not requeue, the other run had, so its state had changed");
        foreach (var id in ids)
        {
            var job = (await api.Store.GetJobAsync(id, Ct))!;
            (job.State, job.Attempt, job.CancellationRequested).Should().Be((JobState.Enqueued, 0, false), id.ToString());
            (await api.Store.GetJobHistoryAsync(id, Ct))!.Count(t => t.Reason == JobTransitionReason.Requeued).Should().Be(1, id.ToString());
        }
    }

    /// <summary>Opens a session of the test's own that holds the row locks the statement takes until it commits or ends.</summary>
    private static async Task<Holder> HoldAsync(TestDatabase db, string sql)
    {
        var connection = await db.OpenAsync();
        var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            (await command.ExecuteNonQueryAsync(Ct)).Should().Be(1, "the statement locks one row");
        }

        return new Holder(connection, transaction);
    }

    /// <summary>Waits until <paramref name="count"/> sessions on the database wait for a lock.</summary>
    private static Task WaitersAsync(TestDatabase db, int count) =>
        Polling.UntilAsync(
            async () => await db.ScalarAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") >= count,
            $"{count} writers wait for the held row");

    private sealed class Holder(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public Task CommitAsync(CancellationToken ct) => transaction.CommitAsync(ct);

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
