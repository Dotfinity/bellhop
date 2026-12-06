using System.Reflection;
using Bellhop.Jobs;
using Bellhop.Redis.Keys;
using Bellhop.Redis.Notifications;
using Bellhop.Redis.Server;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Redis.Tests.Notifications;

/// <summary>
/// Which store writes publish a Redis wake-up with UseRedisNotifications, and where: a write whose result shows a job
/// entered Enqueued publishes "1" on the namespace's wake channel, a change that may admit claims on the controls
/// channel, and nothing else publishes, reads included; every call reaches the wrapped store and returns its result
/// unchanged. The wrapped store's answers are scripted, and the multiplexer records each PUBLISH as it is sent.
/// </summary>
public sealed class NotificationPublishTests : IAsyncDisposable
{
    private const string _wake = "wake";
    private const string _controls = "controls";

    private static readonly TimeSpan _within = TimeSpan.FromSeconds(10);

    // How long a PUBLISH a call asked for may take to show after the sentinels' did: it is sent on the thread pool at
    // once, so far less than this.
    private static readonly TimeSpan _quiet = TimeSpan.FromMilliseconds(150);

    private static readonly string _wakeChannel = NotificationCommands.WakeChannel(RedisKeyPrefix.Default);
    private static readonly string _controlsChannel = NotificationCommands.ControlsChannel(RedisKeyPrefix.Default);

    private static readonly JobId _id = new("1");

    private readonly FakePublishes _redis = new();
    private readonly ScriptedStore _script;
    private readonly RedisNotifyingJobStore _store;

    public NotificationPublishTests()
    {
        (var inner, _script) = ScriptedStore.Over(new InMemoryJobStore(new FakeTimeProvider(ConformanceTime.Start)));
        _store = new RedisNotifyingJobStore(
            inner, ownsInner: false, new RedisConnection(_redis.Multiplexer), new RedisNotificationOptions(), StoreNamespace.Default, NullLoggerFactory.Instance);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The cases, each a store member, the result the wrapped store gives, the call, and the channel it publishes on.</summary>
    private static readonly Dictionary<string, Case> _cases = new(StringComparer.Ordinal)
    {
        ["create enqueued"] = new(nameof(IJobStore.CreateJobAsync), Created(JobState.Enqueued), s => s.CreateJobAsync(NewJob(), "node-a", Ct), _wake),
        ["create, state not reported"] = new(nameof(IJobStore.CreateJobAsync), Created(null), s => s.CreateJobAsync(NewJob(), "node-a", Ct), _wake),
        ["create scheduled"] = new(nameof(IJobStore.CreateJobAsync), Created(JobState.Scheduled), s => s.CreateJobAsync(NewJob(), "node-a", Ct), null),
        ["create duplicate"] = new(nameof(IJobStore.CreateJobAsync), Duplicate, s => s.CreateJobAsync(NewJob(), "node-a", Ct), null),
        ["create rescheduled"] = new(nameof(IJobStore.CreateJobAsync), new JobCreation(_id, JobCreationOutcome.Rescheduled), s => s.CreateJobAsync(NewJob(), "node-a", Ct), null),
        ["create in a transaction, enqueued"] = new(nameof(IJobStore.CreateJobInTransactionAsync), Created(JobState.Enqueued), s => s.CreateJobInTransactionAsync(NewJob(), null!, "node-a", Ct), null),
        ["create many, one enqueued"] = new(nameof(IJobStore.CreateJobsAsync), new[] { Duplicate, Created(JobState.Enqueued) }, s => s.CreateJobsAsync([NewJob(), NewJob()], "node-a", Ct), _wake),
        ["create many, none enqueued"] = new(nameof(IJobStore.CreateJobsAsync), new[] { Created(JobState.Scheduled), Duplicate }, s => s.CreateJobsAsync([NewJob(), NewJob()], "node-a", Ct), null),
        ["create many, nothing"] = new(nameof(IJobStore.CreateJobsAsync), Array.Empty<JobCreation>(), s => s.CreateJobsAsync([], "node-a", Ct), null),
        ["continuation enqueued"] = new(nameof(IJobStore.CreateContinuationAsync), Created(JobState.Enqueued), s => s.CreateContinuationAsync(NewJob(), default!, "node-a", Ct), _wake),
        ["continuation awaiting"] = new(nameof(IJobStore.CreateContinuationAsync), Created(JobState.Awaiting), s => s.CreateContinuationAsync(NewJob(), default!, "node-a", Ct), null),
        ["continuation not created"] = new(nameof(IJobStore.CreateContinuationAsync), null, s => s.CreateContinuationAsync(NewJob(), default!, "node-a", Ct), null),
        ["chain, first step enqueued"] = new(nameof(IJobStore.CreateChainAsync), new[] { Created(JobState.Enqueued), Created(JobState.Awaiting) }, s => s.CreateChainAsync([NewJob(), NewJob()], "node-a", Ct), _wake),
        ["chain, all awaiting"] = new(nameof(IJobStore.CreateChainAsync), new[] { Created(JobState.Scheduled), Created(JobState.Awaiting) }, s => s.CreateChainAsync([NewJob(), NewJob()], "node-a", Ct), null),
        ["batch, a member enqueued"] = new(nameof(IJobStore.CreateBatchAsync), new BatchCreation("b1", BatchState.Open, [Created(JobState.Enqueued)], []), s => s.CreateBatchAsync(null!, "node-a", Ct), _wake),
        ["batch, a continuation enqueued"] = new(nameof(IJobStore.CreateBatchAsync), new BatchCreation("b1", BatchState.Open, [Created(JobState.Scheduled)], [Created(JobState.Enqueued)]), s => s.CreateBatchAsync(null!, "node-a", Ct), _wake),
        ["batch, nothing enqueued"] = new(nameof(IJobStore.CreateBatchAsync), new BatchCreation("b1", BatchState.Open, [Created(JobState.Scheduled)], [Created(JobState.Awaiting)]), s => s.CreateBatchAsync(null!, "node-a", Ct), null),
        ["batch refused"] = new(nameof(IJobStore.CreateBatchAsync), new BatchCreation(null, null, [Duplicate], []), s => s.CreateBatchAsync(null!, "node-a", Ct), null),
        ["promote some"] = new(nameof(IJobStore.PromoteDueJobsAsync), new JobPromotion([_id], null), s => s.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "node-a", Ct), _wake),
        ["promote none"] = new(nameof(IJobStore.PromoteDueJobsAsync), new JobPromotion([], null), s => s.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "node-a", Ct), null),
        ["return unroutable some"] = new(nameof(IJobStore.ReturnUnroutableJobsAsync), new[] { _id }, s => s.ReturnUnroutableJobsAsync(null!, 10, Ct), _wake),
        ["return unroutable none"] = new(nameof(IJobStore.ReturnUnroutableJobsAsync), Array.Empty<JobId>(), s => s.ReturnUnroutableJobsAsync(null!, 10, Ct), null),
        ["recover, a job enqueued"] = new(nameof(IJobStore.RecoverExpiredLeasesAsync), new LeaseRecovery([Job(JobState.DeadLettered), Job(JobState.Enqueued)], ResolvedContinuations.None), s => s.RecoverExpiredLeasesAsync(10, "node-a", Ct), _wake),
        ["recover, a continuation released"] = new(nameof(IJobStore.RecoverExpiredLeasesAsync), new LeaseRecovery([Job(JobState.DeadLettered)], Released(JobState.Enqueued)), s => s.RecoverExpiredLeasesAsync(10, "node-a", Ct), _wake),
        ["recover, retries scheduled"] = new(nameof(IJobStore.RecoverExpiredLeasesAsync), new LeaseRecovery([Job(JobState.Failed), Job(JobState.Scheduled)], Released(JobState.Cancelled)), s => s.RecoverExpiredLeasesAsync(10, "node-a", Ct), null),
        ["recover none"] = new(nameof(IJobStore.RecoverExpiredLeasesAsync), LeaseRecovery.None, s => s.RecoverExpiredLeasesAsync(10, "node-a", Ct), null),
        ["release"] = new(nameof(IJobStore.ReleaseJobAsync), true, s => s.ReleaseJobAsync(_id, "token", "node-a", Ct), _wake),
        ["release refused"] = new(nameof(IJobStore.ReleaseJobAsync), false, s => s.ReleaseJobAsync(_id, "token", "node-a", Ct), null),
        ["requeue"] = new(nameof(IJobStore.RequeueJobAsync), new JobRequeue(Job(JobState.Enqueued), JobState.DeadLettered, JobRequeueOutcome.Requeued), s => s.RequeueJobAsync(_id, "node-a", null, Ct), _wake),
        ["requeue refused"] = new(nameof(IJobStore.RequeueJobAsync), new JobRequeue(Job(JobState.Processing), JobState.Processing, JobRequeueOutcome.StateRefused), s => s.RequeueJobAsync(_id, "node-a", null, Ct), null),
        ["requeue, key held"] = new(nameof(IJobStore.RequeueJobAsync), new JobRequeue(Job(JobState.DeadLettered), JobState.DeadLettered, JobRequeueOutcome.KeyHeld, new JobId("2")), s => s.RequeueJobAsync(_id, "node-a", null, Ct), null),
        ["requeue, no job"] = new(nameof(IJobStore.RequeueJobAsync), null, s => s.RequeueJobAsync(_id, "node-a", null, Ct), null),
        ["succeed, a continuation released"] = new(nameof(IJobStore.MarkJobSucceededAsync), Released(JobState.Enqueued), s => s.MarkJobSucceededAsync(_id, "token", "node-a", null, Ct), _wake),
        ["succeed, continuations cancelled"] = new(nameof(IJobStore.MarkJobSucceededAsync), Released(JobState.Cancelled), s => s.MarkJobSucceededAsync(_id, "token", "node-a", null, Ct), null),
        ["succeed, none"] = new(nameof(IJobStore.MarkJobSucceededAsync), ResolvedContinuations.None, s => s.MarkJobSucceededAsync(_id, "token", "node-a", null, Ct), null),
        ["succeed, lease lost"] = new(nameof(IJobStore.MarkJobSucceededAsync), null, s => s.MarkJobSucceededAsync(_id, "token", "node-a", null, Ct), null),
        ["succeed with result, a continuation released"] = new(nameof(IJobStore.MarkJobSucceededWithResultAsync), Released(JobState.Enqueued), s => s.MarkJobSucceededWithResultAsync(_id, "token", "node-a", null, null!, Ct), _wake),
        ["succeed with result, none"] = new(nameof(IJobStore.MarkJobSucceededWithResultAsync), ResolvedContinuations.None, s => s.MarkJobSucceededWithResultAsync(_id, "token", "node-a", null, null!, Ct), null),
        ["fail, a continuation released"] = new(nameof(IJobStore.MarkJobFailedAsync), Released(JobState.Enqueued), s => s.MarkJobFailedAsync(_id, "token", "node-a", null!, null, JobTransitionReason.Failed, null, Ct), _wake),
        ["fail, retry scheduled"] = new(nameof(IJobStore.MarkJobFailedAsync), ResolvedContinuations.None, s => s.MarkJobFailedAsync(_id, "token", "node-a", null!, TimeSpan.Zero, JobTransitionReason.Failed, null, Ct), null),
        ["cancelled run, a continuation released"] = new(nameof(IJobStore.MarkJobCancelledAsync), Released(JobState.Enqueued), s => s.MarkJobCancelledAsync(_id, "token", "node-a", null, null, Ct), _wake),
        ["cancelled run, none"] = new(nameof(IJobStore.MarkJobCancelledAsync), null, s => s.MarkJobCancelledAsync(_id, "token", "node-a", null, null, Ct), null),
        ["cancel, a continuation released"] = new(nameof(IJobStore.CancelJobAsync), new JobCancellation(Job(JobState.Cancelled), JobState.Enqueued, true, Released(JobState.Enqueued)), s => s.CancelJobAsync(_id, "node-a", Ct), _wake),
        ["cancel, none released"] = new(nameof(IJobStore.CancelJobAsync), new JobCancellation(Job(JobState.Cancelled), JobState.Enqueued, true), s => s.CancelJobAsync(_id, "node-a", Ct), null),
        ["cancel, no job"] = new(nameof(IJobStore.CancelJobAsync), null, s => s.CancelJobAsync(_id, "node-a", Ct), null),
        ["delete, a continuation released"] = new(nameof(IJobStore.DeleteJobAsync), new JobDeletion(Job(JobState.Enqueued), Released(JobState.Enqueued)), s => s.DeleteJobAsync(_id, "node-a", Ct), _wake),
        ["delete, an enqueued job alone"] = new(nameof(IJobStore.DeleteJobAsync), new JobDeletion(Job(JobState.Enqueued)), s => s.DeleteJobAsync(_id, "node-a", Ct), null),
        ["delete, no job"] = new(nameof(IJobStore.DeleteJobAsync), null, s => s.DeleteJobAsync(_id, "node-a", Ct), null),
        ["retention, a continuation released"] = new(nameof(IJobStore.RemoveExpiredJobsAsync), new JobRemoval([Job(JobState.Succeeded)], Released(JobState.Enqueued)), s => s.RemoveExpiredJobsAsync(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 10, "node-a", Ct), _wake),
        ["retention, none released"] = new(nameof(IJobStore.RemoveExpiredJobsAsync), new JobRemoval([Job(JobState.Succeeded)]), s => s.RemoveExpiredJobsAsync(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 10, "node-a", Ct), null),
        ["batch retention, a continuation released"] = new(nameof(IJobStore.RemoveExpiredBatchesAsync), new[] { new BatchRemoval(Batch(), [], ResolvedContinuations.None), new BatchRemoval(Batch(), [Job(JobState.Succeeded)], Released(JobState.Enqueued)) }, s => s.RemoveExpiredBatchesAsync(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 10, "node-a", Ct), _wake),
        ["batch retention, none released"] = new(nameof(IJobStore.RemoveExpiredBatchesAsync), new[] { new BatchRemoval(Batch(), [Job(JobState.Succeeded)], Released(JobState.Cancelled)) }, s => s.RemoveExpiredBatchesAsync(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 10, "node-a", Ct), null),
        ["batch retention, nothing"] = new(nameof(IJobStore.RemoveExpiredBatchesAsync), Array.Empty<BatchRemoval>(), s => s.RemoveExpiredBatchesAsync(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 10, "node-a", Ct), null),
        ["occurrence started"] = new(nameof(IJobStore.CreateOccurrenceAsync), Decision(Job(JobState.Enqueued)), s => s.CreateOccurrenceAsync(null!, "node-a", Ct), _wake),
        ["occurrence cancelled an earlier one, releasing a continuation"] = new(nameof(IJobStore.CreateOccurrenceAsync), Decision(null, new JobCancellation(Job(JobState.Cancelled), JobState.Enqueued, true, Released(JobState.Enqueued))), s => s.CreateOccurrenceAsync(null!, "node-a", Ct), _wake),
        ["occurrence waiting"] = new(nameof(IJobStore.CreateOccurrenceAsync), Decision(null, new JobCancellation(Job(JobState.Processing), JobState.Processing, true)), s => s.CreateOccurrenceAsync(null!, "node-a", Ct), null),
        ["waiting occurrences started"] = new(nameof(IJobStore.StartWaitingOccurrencesAsync), new[] { Decision(null), Decision(Job(JobState.Enqueued)) }, s => s.StartWaitingOccurrencesAsync(10, "node-a", Ct), _wake),
        ["waiting occurrences, none started"] = new(nameof(IJobStore.StartWaitingOccurrencesAsync), new[] { Decision(null) }, s => s.StartWaitingOccurrencesAsync(10, "node-a", Ct), null),
        ["recurring write started an occurrence"] = new(nameof(IJobStore.WriteRecurringJobAsync), new RecurringJobWriteResult(null, [Decision(Job(JobState.Enqueued))], null), s => s.WriteRecurringJobAsync(null!, "node-a", Ct), _wake),
        ["recurring write, none started"] = new(nameof(IJobStore.WriteRecurringJobAsync), new RecurringJobWriteResult(null, [Decision(null)], null), s => s.WriteRecurringJobAsync(null!, "node-a", Ct), null),
        ["recurring write refused"] = new(nameof(IJobStore.WriteRecurringJobAsync), null, s => s.WriteRecurringJobAsync(null!, "node-a", Ct), null),
        ["queue resumed"] = new(nameof(IJobStore.SetQueuePausedAsync), true, s => s.SetQueuePausedAsync("mail", paused: false, Ct), _controls),
        ["queue paused"] = new(nameof(IJobStore.SetQueuePausedAsync), true, s => s.SetQueuePausedAsync("mail", paused: true, Ct), null),
        ["queue resumed, unchanged"] = new(nameof(IJobStore.SetQueuePausedAsync), false, s => s.SetQueuePausedAsync("mail", paused: false, Ct), null),
        ["maintenance off"] = new(nameof(IJobStore.SetMaintenanceAsync), true, s => s.SetMaintenanceAsync(maintenanceOn: false, Ct), _controls),
        ["maintenance on"] = new(nameof(IJobStore.SetMaintenanceAsync), true, s => s.SetMaintenanceAsync(maintenanceOn: true, Ct), null),
        ["maintenance off, unchanged"] = new(nameof(IJobStore.SetMaintenanceAsync), false, s => s.SetMaintenanceAsync(maintenanceOn: false, Ct), null),
        ["queue limit changed"] = new(nameof(IJobStore.SetQueueConcurrencyLimitAsync), true, s => s.SetQueueConcurrencyLimitAsync("mail", 3, Ct), _controls),
        ["queue limit unchanged"] = new(nameof(IJobStore.SetQueueConcurrencyLimitAsync), false, s => s.SetQueueConcurrencyLimitAsync("mail", 3, Ct), null),
        ["key max changed"] = new(nameof(IJobStore.SetConcurrencyKeyMaxAsync), true, s => s.SetConcurrencyKeyMaxAsync("tenant", null, Ct), _controls),
        ["key max unchanged"] = new(nameof(IJobStore.SetConcurrencyKeyMaxAsync), false, s => s.SetConcurrencyKeyMaxAsync("tenant", null, Ct), null),
        ["rate limit changed"] = new(nameof(IJobStore.SetRateLimitAsync), true, s => s.SetRateLimitAsync("api", null, Ct), _controls),
        ["rate limit unchanged"] = new(nameof(IJobStore.SetRateLimitAsync), false, s => s.SetRateLimitAsync("api", null, Ct), null),
        ["unroutable marked"] = new(nameof(IJobStore.MarkUnroutableJobsAsync), new[] { Job(JobState.Unroutable) }, s => s.MarkUnroutableJobsAsync(TimeSpan.Zero, TimeSpan.Zero, 10, "node-a", Ct), null),
    };

    public static TheoryData<string> CaseNames => [.. _cases.Keys];

    /// <summary>Every member of the store and its index that no case publishes for, the wait for work aside.</summary>
    public static TheoryData<string> NeverPublishing =>
    [
        .. typeof(IJobStore).GetMethods().Concat(typeof(IJobIndex).GetMethods())
            .Select(m => m.Name)
            .Except(_cases.Values.Where(c => c.Channel is not null).Select(c => c.Member))
            .Except([nameof(IJobStore.WaitForWorkAsync)])
            .Order(StringComparer.Ordinal),
    ];

    [Theory]
    [Trait("Req", "REQ-516")]
    [MemberData(nameof(CaseNames))]
    public async Task AWrite_PublishesOnItsChannel_OnlyWhenItsResultMadeWorkAvailable(string name)
    {
        var (member, result, call, channel) = _cases[name];
        _script.Answer(member, result);

        var task = call(_store);
        await task;

        Result(task).Should().Be(result, "the wrapper returns the wrapped store's result unchanged");
        _script.Calls.Should().Equal([member], "the call reached the wrapped store, once");
        var (wake, controls) = await PublishedAfterAsync();
        wake.Should().Be(channel == _wake ? 1 : 0, "{0} publishes on the wake channel only when its result shows a job entered Enqueued", name);
        controls.Should().Be(channel == _controls ? 1 : 0, "{0} publishes on the controls channel only when it may admit claims", name);
    }

    [Theory]
    [Trait("Req", "REQ-516")]
    [Trait("Req", "INV-501")]
    [MemberData(nameof(NeverPublishing))]
    public async Task EveryOtherMember_PassesToTheWrappedStore_AndNeverTouchesRedis(string member)
    {
        var method = typeof(IJobStore).GetMethod(member) ?? typeof(IJobIndex).GetMethod(member)!;
        _script.Answer(member, method.ReturnType.IsGenericType && method.ReturnType.GetGenericArguments()[0].IsValueType
            ? Activator.CreateInstance(method.ReturnType.GetGenericArguments()[0])
            : null);

        var task = (Task)method.Invoke(_store, [.. method.GetParameters().Select(Argument)])!;
        await task;

        _script.Calls.Should().Equal([member], "every call reaches the wrapped store");
        var (wake, controls) = await PublishedAfterAsync();
        (wake, controls).Should().Be((0, 0), "{0} never publishes", member);
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task EveryPublish_SendsTheMessageOne_OnTheDocumentedChannelsOfTheConfiguredPrefixAndNamespace()
    {
        var redis = new FakePublishes();
        var (inner, script) = ScriptedStore.Over(new InMemoryJobStore(new FakeTimeProvider(ConformanceTime.Start)));
        await using var store = new RedisNotifyingJobStore(
            inner, ownsInner: false, new RedisConnection(redis.Multiplexer), new RedisNotificationOptions { KeyPrefix = "app1:" }, "orders", NullLoggerFactory.Instance);
        script.Answer(nameof(IJobStore.ReleaseJobAsync), true);
        script.Answer(nameof(IJobStore.SetMaintenanceAsync), true);

        await store.ReleaseJobAsync(_id, "token", "node-a", Ct);
        await store.SetMaintenanceAsync(maintenanceOn: false, Ct);

        await Polling.UntilAsync(() => Task.FromResult(redis.Published.Count == 2), "both writes published", _within);
        redis.Published.Should().BeEquivalentTo([("app1:{_shared}{orders}:wake", "1"), ("app1:{_shared}:controls", "1")]);
    }

    public async ValueTask DisposeAsync() => await _store.DisposeAsync();

    /// <summary>
    /// What the call under test published on each channel. Two writes known to publish follow it, one per channel: a
    /// PUBLISH the call asked for comes before theirs, or makes one more after it when it was still in flight, so it shows
    /// in the count either way.
    /// </summary>
    private async Task<(int Wake, int Controls)> PublishedAfterAsync()
    {
        _script.Answer(nameof(IJobStore.PromoteDueJobsAsync), new JobPromotion([_id], null));
        _script.Answer(nameof(IJobStore.SetRateLimitAsync), true);
        await _store.PromoteDueJobsAsync(1, TimeSpan.FromSeconds(1), "sentinel", Ct);
        await _store.SetRateLimitAsync("sentinel", null, Ct);

        await Polling.UntilAsync(
            () => Task.FromResult(_redis.Count(_wakeChannel) >= 1 && _redis.Count(_controlsChannel) >= 1), "the sentinels published", _within);
        await Task.Delay(_quiet, Ct);
        _redis.Published.Should().OnlyContain(p => p.Message == "1" && (p.Channel == _wakeChannel || p.Channel == _controlsChannel));
        return (_redis.Count(_wakeChannel) - 1, _redis.Count(_controlsChannel) - 1);
    }

    private static object? Result(Task task) => task.GetType().GetProperty(nameof(Task<object>.Result))?.GetValue(task);

    private static object? Argument(ParameterInfo parameter) =>
        parameter.ParameterType == typeof(CancellationToken) ? Ct
        : parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType)
        : null;

    private static NewJob NewJob() => new("PlainJob", "{}", "default");

    private static JobCreation Created(JobState? state) => new(_id, JobCreationOutcome.Created, state);

    private static JobCreation Duplicate => new(_id, JobCreationOutcome.Duplicate);

    private static JobInfo Job(JobState state) =>
        new() { Id = _id, Name = "PlainJob", State = state, Queue = "default", Payload = "{}", CreatedAt = ConformanceTime.Start };

    private static ResolvedContinuations Released(JobState state) => new([Job(state)]);

    private static BatchInfo Batch() =>
        new() { Id = "b1", Name = "nightly", State = BatchState.Succeeded, CreatedAt = ConformanceTime.Start, MemberCount = 1 };

    private static OccurrenceDecision Decision(JobInfo? job, params JobCancellation[] cancellations) =>
        new(
            new RecurringOccurrence
            {
                Id = 1,
                RecurringJobName = "nightly",
                State = job is null ? RecurringOccurrenceState.Waiting : RecurringOccurrenceState.Started,
                ScheduledFor = ConformanceTime.Start,
            },
            job,
            cancellations);

    private sealed record Case(string Member, object? Result, Func<IJobStore, Task> Call, string? Channel);
}
