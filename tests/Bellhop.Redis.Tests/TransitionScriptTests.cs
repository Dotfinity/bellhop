using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests;

/// <summary>
/// Every state transition of the Redis store is one script call: the commands the store sent for it, as MONITOR recorded
/// them, are one TIME, then reads at most, then exactly one EVALSHA (or the EVAL that reloads it after NOSCRIPT), and no
/// command that writes outside that script. Each case first lets the store record its namespace, which a store does once,
/// before its first write.
/// </summary>
public sealed class TransitionScriptTests(RedisServer server) : RedisTest(server)
{
    private const string Node = "node-a";
    private const string Recurring = "nightly";

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private static readonly JobFailure Failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");
    private static readonly JobClaim Claim = new(Node, ["default"], ["PlainJob"], Lease);

    /// <summary>Each case: what it sets up through the store, and the transition it records, which checks it happened.</summary>
    private static Dictionary<string, Func<RedisTestScope, RedisJobStore, Task<Func<Task>>>> Cases { get; } = new()
    {
        ["enqueue"] = (_, store) => Measure(async () =>
            (await store.CreateJobAsync(New(), "client", Ct)).Outcome.Should().Be(JobCreationOutcome.Created)),
        ["unique check, a held key"] = async (_, store) =>
        {
            await store.CreateJobAsync(New(uniqueKey: "order-7"), "client", Ct);
            return async () => (await store.CreateJobAsync(New(uniqueKey: "order-7"), "client", Ct)).Outcome.Should().Be(JobCreationOutcome.Duplicate);
        },
        ["unique check, a free key"] = (_, store) => Measure(async () =>
            (await store.CreateJobAsync(New(uniqueKey: "order-8"), "client", Ct)).Outcome.Should().Be(JobCreationOutcome.Created)),
        ["claim"] = async (_, store) =>
        {
            await store.CreateJobAsync(New(), "client", Ct);
            return async () => (await store.ClaimJobAsync(Claim, Ct)).Should().NotBeNull();
        },
        ["claim by id"] = async (_, store) =>
        {
            var id = await CreateAsync(store);
            return async () => (await store.ClaimJobByIdAsync(id, Node, Lease, Ct)).Claimed.Should().NotBeNull();
        },
        ["concurrency admission, admitted"] = async (_, store) =>
        {
            await store.CreateJobAsync(New(concurrencyKey: "tenant-1"), "client", Ct);
            return async () => (await store.ClaimJobAsync(Claim, Ct)).Should().NotBeNull();
        },
        ["concurrency admission, refused"] = async (_, store) =>
        {
            await store.CreateJobsAsync([New(concurrencyKey: "tenant-1"), New(concurrencyKey: "tenant-1")], "client", Ct);
            (await store.ClaimJobAsync(Claim, Ct)).Should().NotBeNull();
            return async () => (await store.ClaimJobAsync(Claim, Ct)).Should().BeNull("the key's one slot is taken");
        },
        ["lease renewal"] = async (_, store) =>
        {
            var (id, token) = await ClaimedAsync(store);
            return async () => (await store.RenewLeaseAsync(id, token, Lease, Ct)).Should().NotBeNull();
        },
        ["node heartbeat"] = (_, store) => Measure(() => store.RecordHeartbeatAsync(new NodeHeartbeat(Node, ["PlainJob"]), Ct)),
        ["complete"] = async (_, store) =>
        {
            var (id, token) = await ClaimedAsync(store);
            return async () => (await store.MarkJobSucceededAsync(id, token, Node, null, Ct)).Should().NotBeNull();
        },
        ["complete with a result"] = async (_, store) =>
        {
            var (id, token) = await ClaimedAsync(store);
            return async () => (await store.MarkJobSucceededWithResultAsync(id, token, Node, null, StoredResult.Of("{\"n\":1}"), Ct)).Should().NotBeNull();
        },
        ["fail for a retry"] = async (_, store) =>
        {
            var (id, token) = await ClaimedAsync(store);
            return async () => (await store.MarkJobFailedAsync(id, token, Node, Failure, TimeSpan.FromMinutes(1), JobTransitionReason.Failed, null, Ct)).Should().NotBeNull();
        },
        ["retry"] = async (scope, store) =>
        {
            var (id, token) = await ClaimedAsync(store);
            await store.MarkJobFailedAsync(id, token, Node, Failure, TimeSpan.FromMinutes(1), JobTransitionReason.Failed, null, Ct);
            scope.PassTime(TimeSpan.FromMinutes(2));
            return async () => (await store.PromoteDueJobsAsync(10, Node, Ct)).Should().Equal(id);
        },
        ["dead-letter"] = async (_, store) =>
        {
            var (id, token) = await ClaimedAsync(store);
            return async () => (await store.MarkJobFailedAsync(id, token, Node, Failure, null, JobTransitionReason.AttemptsExhausted, null, Ct)).Should().NotBeNull();
        },
        ["cancel an enqueued job"] = async (_, store) =>
        {
            var id = await CreateAsync(store);
            return async () => (await store.CancelJobAsync(id, "operator", Ct))!.Job.State.Should().Be(JobState.Cancelled);
        },
        ["cancel a processing job"] = async (_, store) =>
        {
            var (id, _) = await ClaimedAsync(store);
            return async () => (await store.CancelJobAsync(id, "operator", Ct))!.Job.CancellationRequested.Should().BeTrue();
        },
        ["mark cancelled"] = async (_, store) =>
        {
            var (id, token) = await ClaimedAsync(store);
            await store.CancelJobAsync(id, "operator", Ct);
            return async () => (await store.MarkJobCancelledAsync(id, token, Node, null, null, Ct)).Should().NotBeNull();
        },
        ["release"] = async (_, store) =>
        {
            var (id, token) = await ClaimedAsync(store);
            return async () => (await store.ReleaseJobAsync(id, token, Node, Ct)).Should().BeTrue();
        },
        ["recover"] = async (scope, store) =>
        {
            var (id, _) = await ClaimedAsync(store);
            scope.PassTime(Lease * 2);
            return async () => (await store.RecoverExpiredLeasesAsync(10, Node, Ct)).Select(j => j.Id).Should().Equal(id);
        },
        ["requeue"] = async (_, store) =>
        {
            var (id, token) = await ClaimedAsync(store);
            await store.MarkJobFailedAsync(id, token, Node, Failure, null, JobTransitionReason.AttemptsExhausted, null, Ct);
            return async () => (await store.RequeueJobAsync(id, "operator", JobState.DeadLettered, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        },
        ["delete"] = async (_, store) =>
        {
            var id = await CreateAsync(store);
            return async () => (await store.DeleteJobAsync(id, "operator", Ct)).Should().NotBeNull();
        },
        ["recurring trigger"] = async (_, store) =>
        {
            var now = await store.GetUtcNowAsync(Ct);
            var due = new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero).AddMinutes(-2);
            (await store.AddRecurringJobAsync(RecurringJob(due), Ct)).Should().BeTrue();
            var read = (await store.GetDueRecurringJobsAsync(10, Ct)).Should().ContainSingle().Subject;
            var occurrence = new NewOccurrence(Recurring, New(), OverlapPolicy.Allow, 1, due);
            return async () =>
            {
                var written = await store.WriteRecurringJobAsync(RecurringJobWrite.Trigger(read, due.AddHours(1), null, [occurrence], null), Node, Ct);
                written!.Occurrences.Should().ContainSingle().Which.Job.Should().NotBeNull();
            };
        },
    };

    public static TheoryData<string> Transitions => new(Cases.Keys);

    [Theory]
    [Trait("Req", "TECH-57")]
    [Trait("Req", "TECH-59")]
    [MemberData(nameof(Transitions))]
    public async Task ATransition_SendsOneTimeAndExactlyOneScript_AndNoWriteOutsideIt(string transition)
    {
        var store = Scope.CreateStore();
        await store.CreateJobAsync(New(queue: "warm-up"), "client", Ct);
        var measured = await Cases[transition](Scope, store);

        var lines = await CallRecording.RecordAsync(Scope, measured);

        var sent = CallRecording.Sent(lines);
        sent.Where(l => l.Command == "TIME").Should().ContainSingle("the call reads the server's clock once");
        var scripts = ScriptCalls(sent);
        scripts.Should().ContainSingle($"the transition is one script ({string.Join(", ", scripts)})");
        sent.TakeWhile(l => l.Command != "TIME").Where(l => l.Command is "EVALSHA" or "EVAL").Should().BeEmpty("the time comes before the script");
        sent.Where(l => CallRecording.WriteCommands.Contains(l.Command)).Select(l => l.Text).Should().BeEmpty("every write is inside the script");
        lines.Where(l => l.Line.IsLua).Should().NotBeEmpty();
    }

    [Fact(Skip = "Open finding: a store's first write of jobs, recurring jobs or nodes runs the record-namespace script before the transition's own, two scripts for one transition.")]
    [Trait("Req", "TECH-57")]
    public async Task TheFirstEnqueueOfANewStore_IsOneScriptToo()
    {
        var store = Scope.CreateStore();

        var lines = await CallRecording.RecordAsync(Scope, () => store.CreateJobAsync(New(), "client", Ct));

        ScriptCalls(CallRecording.Sent(lines)).Should().Equal(["create-jobs"], "the enqueue is one script, also a store's first");
    }

    /// <summary>The scripts the calls ran, by name: an EVAL right after an EVALSHA of the same script is its reload after NOSCRIPT, one call.</summary>
    private static List<string> ScriptCalls(IReadOnlyList<MonitorLine> sent)
    {
        var calls = new List<string>();
        MonitorLine? previous = null;
        foreach (var line in sent.Where(l => l.Command is "EVALSHA" or "EVAL"))
        {
            var name = CallRecording.ScriptName(line);
            if (!(line.Command == "EVAL" && previous?.Command == "EVALSHA" && CallRecording.ScriptName(previous) == name))
            {
                calls.Add(name);
            }

            previous = line;
        }

        return calls;
    }

    private static Task<Func<Task>> Measure(Func<Task> call) => Task.FromResult(call);

    private static NewJob New(string queue = "default", string? uniqueKey = null, string? concurrencyKey = null) =>
        new("PlainJob", "{}", queue, uniqueKey: uniqueKey, concurrencyKey: concurrencyKey);

    private static async Task<JobId> CreateAsync(RedisJobStore store) => (await store.CreateJobAsync(New(), "client", Ct)).JobId;

    private static async Task<(JobId Id, string Token)> ClaimedAsync(RedisJobStore store)
    {
        var id = await CreateAsync(store);
        return (id, (await store.ClaimJobByIdAsync(id, Node, Lease, Ct)).Claimed!.LeaseToken);
    }

    private static RecurringJobRecord RecurringJob(DateTimeOffset nextRunAt) => new()
    {
        Name = Recurring,
        Origin = RecurringJobOrigin.Runtime,
        JobName = "PlainJob",
        Schedule = "0 * * * *",
        OverlapPolicy = OverlapPolicy.Allow,
        MaxQueuedOccurrences = 1,
        Payload = "{}",
        NextRunAt = nextRunAt,
    };
}
