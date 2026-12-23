using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Redis.Tests.Storage;

/// <summary>
/// A job's captured log and result live exactly as long as its hash: none has an expiry while the hash has none, each
/// gets the hash's expiry, its state's retention plus the store's grace, in the same script, whenever a state change sets
/// it, and none is left once the hash is gone.
/// The log stops at its limit with the truncation mark, and a result dropped for its size is stored as the mark alone.
/// </summary>
public sealed class LogAndResultExpiryTests(RedisServer server) : RedisTest(server)
{
    private const string _node = "node-a";
    private const int _steps = 150;

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);
    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    // Distinct per state, so a key given another state's expiry would show; the expiry step passes all of them.
    private static readonly BellhopOptions _retention = new()
    {
        RetentionSucceeded = TimeSpan.FromHours(1),
        RetentionCancelled = TimeSpan.FromHours(2),
        RetentionDeadLettered = TimeSpan.FromHours(3),
    };

    // Enqueues, claims and log writes come twice as often, so every run has jobs with logs to finish.
    private static readonly Step[] _weighted = [.. Enum.GetValues<Step>(), Step.Enqueue, Step.Claim, Step.Log];

    private enum Step
    {
        Enqueue,
        Claim,
        Heartbeat,
        Log,
        CompleteWithResult,
        FailForRetry,
        Retry,
        DeadLetter,
        Cancel,
        Requeue,
        Delete,
        Expire,
    }

    [Theory]
    [Trait("Req", "REQ-514")]
    [Trait("Req", "TECH-67")]
    [InlineData(7)]
    [InlineData(58)]
    [InlineData(514)]
    public async Task AfterEveryStepOfARandomLifecycle_AJobsLogAndResultHaveItsHashsTtl_AndNoneOutlivesIt(int seed)
    {
        var store = Scope.CreateStore(bellhop: _retention);
        var probe = Probe(store);
        var random = new Random(seed);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        var covered = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < _steps; i++)
        {
            var step = _weighted[random.Next(_weighted.Length)];
            var jobs = new List<JobInfo>();
            foreach (var id in await probe.JobIdsAsync())
            {
                if (await probe.JobAsync(id) is { } job)
                {
                    jobs.Add(job);
                }
            }

            await TakeAsync(store, step, jobs, tokens, random);

            foreach (var id in (await probe.JobIdsAsync()).Concat(seen).ToList())
            {
                seen.Add(id);
                var ttls = await probe.TtlsAsync(id);
                ttls.Violations(id).Should().BeEmpty($"after step {i} ({step}) of seed {seed}");
                covered.UnionWith(Coverage(ttls));
            }
        }

        covered.Should().Contain(
            ["log, no expiry", "log, with expiry", "result, with expiry", "gone"],
            "the run reached logs and results with and without an expiry, and jobs that were removed");
    }

    [Fact]
    [Trait("Req", "REQ-514")]
    [Trait("Req", "TECH-67")]
    public async Task ADeadLetterKeptForItsDefaultThirtyDays_KeepsItsLogAsLongAsItsHash()
    {
        var store = Scope.CreateStore();
        var probe = Probe(store);
        var (id, token) = await ClaimNewAsync(store);
        (await store.AppendJobLogAsync(id, token, Append(1, "line"), Ct)).Should().Be(JobLogAppendOutcome.Appended);

        (await store.EndRunAsync(id, token, _node, RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct)).Should().NotBeNull();

        var ttls = await probe.TtlsAsync(id.Value);
        var expiry = TimeSpan.FromDays(30) + RedisJobStore.ExpiryGrace;
        ttls.Hash.Should().BeInRange((long)(expiry - TimeSpan.FromMinutes(1)).TotalMilliseconds, (long)expiry.TotalMilliseconds);
        (ttls.Log, ttls.History).Should().Be((ttls.Hash, ttls.Hash), "the log expires with the dead letter, not earlier");
    }

    [Fact]
    [Trait("Req", "REQ-514")]
    [Trait("Req", "TECH-67")]
    [Trait("Req", "TECH-57")]
    public async Task EachStateChange_SetsTheExpiryOfTheHashHistoryLogAndResult_InTheScriptThatMakesIt()
    {
        var store = Scope.CreateStore(bellhop: _retention);
        var probe = Probe(store);
        var (id, token) = await ClaimNewAsync(store);
        (await store.AppendJobLogAsync(id, token, Append(1, "first"), Ct)).Should().Be(JobLogAppendOutcome.Appended);
        (await probe.TtlsAsync(id.Value)).Should().Be(new JobTtls(-1, -1, -1, -2), "a processing job's keys have no expiry");

        var succeeded = await CallRecording.RecordAsync(Scope, () => store.EndRunAsync(id, token, _node, RunOutcome.Succeeded(result: StoredResult.Of("{\"n\":1}")), Ct));
        ShouldExpire(succeeded, store, id.Value, _retention.RetentionSucceeded, "job", "history", "log", "result");
        var afterSuccess = await probe.TtlsAsync(id.Value);
        (afterSuccess.Log, afterSuccess.Result).Should().Be((afterSuccess.Hash, afterSuccess.Hash));

        (await store.RequeueJobAsync(id, "operator", JobState.Succeeded, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        (await probe.TtlsAsync(id.Value)).Should().Be(new JobTtls(-1, -1, -1, -2), "a requeue writes the keys anew without an expiry and removes the result");

        var again = (await store.ClaimJobByIdAsync(id, _node, _lease, Ct)).Claimed!;
        (await store.AppendJobLogAsync(id, again.LeaseToken, Append(2, "second"), Ct)).Should().Be(JobLogAppendOutcome.Appended);
        var deadLettered = await CallRecording.RecordAsync(
            Scope, () => store.EndRunAsync(id, again.LeaseToken, _node, RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct));

        ShouldExpire(deadLettered, store, id.Value, _retention.RetentionDeadLettered, "job", "history", "log", "result");
        var afterDeadLetter = await probe.TtlsAsync(id.Value);
        afterDeadLetter.Hash.Should().BeGreaterThan(afterSuccess.Hash, "the dead letter's retention replaced the success's");
        afterDeadLetter.Log.Should().Be(afterDeadLetter.Hash);
    }

    [Fact]
    [Trait("Req", "REQ-514")]
    [Trait("Req", "TECH-67")]
    public async Task ALogCutAtItsLimit_EndsWithTheMark_AndAResultDroppedForSize_IsTheMarkAlone_BothWithTheHashsTtl()
    {
        var store = Scope.CreateStore(bellhop: _retention);
        var probe = Probe(store);
        var (id, token) = await ClaimNewAsync(store);
        var lines = Enumerable.Range(0, 5).Select(i => Line(1, new string((char)('a' + i), 100))).ToList();

        (await store.AppendJobLogAsync(id, token, new JobLogAppend { Lines = lines, Limit = 250 }, Ct)).Should().Be(JobLogAppendOutcome.Truncated);
        (await store.AppendJobLogAsync(id, token, Append(1, "after the cut"), Ct)).Should().Be(JobLogAppendOutcome.Truncated);
        (await store.EndRunAsync(id, token, _node, RunOutcome.Succeeded(result: StoredResult.Dropped(2 * 1024 * 1024)), Ct)).Should().NotBeNull();

        var log = (await store.GetJobLogAsync(id, Ct))!;
        log.Truncated.Should().BeTrue();
        log.Lines.Select(l => l.Message).Should().Equal(lines[0].Message, lines[1].Message);
        var stored = await Server.AdminDatabase.ListRangeAsync(store.Keys.Log(id.Value));
        stored.Should().HaveCount(3);
        ((string?)stored[^1]).Should().Be("truncated", "the mark follows the last line kept, and nothing after it");
        (await store.GetJobResultAsync(id, Ct)).Should().Be(StoredResult.Dropped(2 * 1024 * 1024));
        (await Server.AdminDatabase.HashGetAllAsync(store.Keys.Result(id.Value))).Select(e => (string)e.Name!).Should().BeEquivalentTo(["size", "dropped"], "no result is stored");
        var ttls = await probe.TtlsAsync(id.Value);
        (ttls.Log, ttls.Result).Should().Be((ttls.Hash, ttls.Hash));
        ttls.Hash.Should().BePositive();
    }

    private JobProbe Probe(RedisJobStore store) => new(Server, store.Keys, ["default"], [0], [_node], ["PlainJob"]);

    private static async Task<(JobId Id, string Token)> ClaimNewAsync(RedisJobStore store)
    {
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        return (id, (await store.ClaimJobByIdAsync(id, _node, _lease, Ct)).Claimed!.LeaseToken);
    }

    /// <summary>
    /// The call sent one script, which gave each of the job's keys named the state's retention plus the grace, and nothing
    /// else an expiry.
    /// </summary>
    private static void ShouldExpire(IReadOnlyList<AttributedLine> call, RedisJobStore store, string id, TimeSpan retention, params string[] keys)
    {
        CallRecording.ScriptCalls(CallRecording.Sent(call)).Should().ContainSingle("the state change is one script");
        var script = call.ToList().FindLastIndex(l => !l.Line.IsLua && l.Line.Command is "EVALSHA" or "EVAL");
        var expires = call.Where(l => l.Line.Command == "EXPIRE").ToList();
        expires.Should().OnlyContain(l => l.Line.IsLua && l.Parent == script, "the expiry is set inside the transition's script");
        var named = keys.Select(k => k switch
        {
            "job" => store.Keys.Job(id),
            "history" => store.Keys.History(id),
            "log" => store.Keys.Log(id),
            _ => store.Keys.Result(id),
        }).Select(k => k.ToString());
        expires.Select(l => l.Line.Arguments[1]).Should().BeEquivalentTo(named);
        expires.Should().OnlyContain(l => l.Line.Arguments[2] == ((long)Math.Ceiling((retention + RedisJobStore.ExpiryGrace).TotalSeconds)).ToString(CultureInfo.InvariantCulture));
    }

    private async Task TakeAsync(RedisJobStore store, Step step, List<JobInfo> jobs, Dictionary<string, string> tokens, Random random)
    {
        JobInfo? Pick(params JobState[] states)
        {
            var candidates = jobs.Where(j => states.Contains(j.State)).ToList();
            return candidates.Count == 0 ? null : candidates[random.Next(candidates.Count)];
        }

        string TokenOf(JobInfo job) => tokens[job.Id.Value];
        switch (step)
        {
            case Step.Enqueue:
                await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", retryDelays: [TimeSpan.FromMinutes(1)]), "client", Ct);
                break;
            case Step.Claim:
                if (await store.ClaimJobAsync(new JobClaim(_node, ["default"], ["PlainJob"], _lease), Ct) is { } claimed)
                {
                    tokens[claimed.Job.Id.Value] = claimed.LeaseToken;
                }

                break;
            case Step.Heartbeat when Pick(JobState.Processing) is { } job:
                (await store.RenewLeaseAsync(job.Id, TokenOf(job), _lease, Ct)).Should().NotBeNull();
                break;
            case Step.Log when Pick(JobState.Processing) is { } job:
                var append = new JobLogAppend { Lines = [Line(job.Attempt, new string('x', random.Next(20, 120)))], Limit = 300 };
                (await store.AppendJobLogAsync(job.Id, TokenOf(job), append, Ct)).Should().NotBe(JobLogAppendOutcome.NotHeld);
                break;
            case Step.CompleteWithResult when Pick(JobState.Processing) is { } job:
                var result = random.Next(2) == 0 ? StoredResult.Of("{\"n\":1}") : StoredResult.Dropped(5_000_000);
                await store.EndRunAsync(job.Id, TokenOf(job), _node, RunOutcome.Succeeded(result: result), Ct);
                break;
            case Step.FailForRetry when Pick(JobState.Processing) is { } job:
                await store.EndRunAsync(job.Id, TokenOf(job), _node, RunOutcome.Failed(_failure, TimeSpan.FromMinutes(1), JobTransitionReason.Failed), Ct);
                break;
            case Step.Retry:
                Scope.PassTime(TimeSpan.FromMinutes(2));
                await store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), _node, Ct);
                break;
            case Step.DeadLetter when Pick(JobState.Processing) is { } job:
                await store.EndRunAsync(job.Id, TokenOf(job), _node, RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct);
                break;
            case Step.Cancel when Pick(JobState.Enqueued, JobState.Failed, JobState.Processing) is { } job:
                await store.CancelJobAsync(job.Id, "operator", Ct);
                if (job.State == JobState.Processing)
                {
                    (await store.EndRunAsync(job.Id, TokenOf(job), _node, RunOutcome.Cancelled(), Ct)).Should().NotBeNull();
                }

                break;
            case Step.Requeue when Pick(JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled) is { } job:
                await store.RequeueJobAsync(job.Id, "operator", null, Ct);
                break;
            case Step.Delete when Pick(JobState.Enqueued, JobState.Failed, JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled) is { } job:
                await store.DeleteJobAsync(job.Id, "operator", Ct);
                break;
            case Step.Expire:
                Scope.PassTime(TimeSpan.FromHours(4));
                await store.RemoveExpiredJobsAsync(
                    _retention.RetentionSucceeded, _retention.RetentionCancelled, _retention.RetentionDeadLettered, 500, _node, Ct);
                break;
        }
    }

    private static IEnumerable<string> Coverage(JobTtls ttls)
    {
        if (ttls.Hash == -2)
        {
            yield return "gone";
        }

        if (ttls.Log != -2)
        {
            yield return ttls.Log > 0 ? "log, with expiry" : "log, no expiry";
        }

        if (ttls.Result > 0)
        {
            yield return "result, with expiry";
        }
    }

    private static JobLogAppend Append(int attempt, string message) => new() { Lines = [Line(attempt, message)], Limit = 64 * 1024 };

    private static JobLogLine Line(int attempt, string message) => new()
    {
        At = DateTimeOffset.UnixEpoch.AddDays(20_000),
        Level = LogLevel.Information,
        Category = "test",
        Message = message,
        Attempt = attempt,
    };
}
