using System.Collections.Concurrent;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Execution;

/// <summary>
/// A handler that keeps running after its node gave it up, because it was abandoned after its timeout or at shutdown, or
/// because the store refused its lease renewal, is warned about and recorded in its attempt, and its node no longer
/// counts it. Worker hosts over the in-memory store, with fake clocks.
/// </summary>
public sealed class DetachmentTests
{
    private static readonly TimeSpan _oneMinute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _fiveSeconds = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _renewalInterval = TimeSpan.FromSeconds(20);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Why a property's handler ends, or is given up.</summary>
    public enum Cause
    {
        Returns,
        ReturnsWithinItsGracePeriod,
        AbandonedAfterItsTimeout,
        AbandonedAtShutdown,
        LostItsLease,
    }

    [Fact]
    [Trait("Req", "REQ-191")]
    [Trait("Req", "REQ-138")]
    public async Task HandlerAbandonedAfterItsTimeout_IsWarnedAboutWithItsJobAttemptAndNode_AndRecordedInThatAttempt()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: Grace(5));
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken, _oneMinute, maxAttempts: 5, attempt: 2);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1, 2), "the handler started");
            await node.AdvanceToAsync(JobNode.Start + _oneMinute);
            await Eventually.Async(() => node.Timers!.StartsOf(_fiveSeconds).Count > 0, "the grace period started");
            await node.AdvanceToAsync(JobNode.Start + _oneMinute + _fiveSeconds);
            await Eventually.Async(() => store.Inner.Job(id).State == JobState.Failed, "the attempt failed for its timeout");

            var abandoned = node.Logged("HandlerAbandoned").Should().ContainSingle().Subject;
            (abandoned.EventId.Id, abandoned.Level, abandoned.Value("JobId"), abandoned.Value("Attempt"), abandoned.Value("Node"))
                .Should().Be((2092, LogLevel.Warning, (object?)id, (object?)2, (object?)node.Id));
            var history = store.Inner.History(id);
            var claim = history.Single(t => t.Reason == JobTransitionReason.Claimed);
            claim.Detachment.Should().Be(AttemptDetachment.Abandoned, "the attempt records that its handler runs on outside the limit");
            history.SkipWhile(t => t != claim).Skip(1).First().Reason.Should().Be(JobTransitionReason.Timeout, "why it was abandoned is the next transition");
            history.Where(t => t != claim).Should().OnlyContain(t => t.Detachment == null);
            node.Logged("DetachmentNotRecorded").Should().BeEmpty();
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-191")]
    [Trait("Req", "REQ-140")]
    public async Task HandlerStillRunningWhenItsJobIsHandedBackAtShutdown_IsWarnedAbout_AndRecordedInThatAttempt()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: ShutdownTesting.ShutdownTimeout(5));
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            var (stop, stoppedAt) = await node.BeginStopAsync();
            await node.AdvanceToAsync(stoppedAt + _fiveSeconds);
            await stop.StoppedAsync();

            store.Inner.Job(id).State.Should().Be(JobState.Enqueued);
            var abandoned = node.Logged("HandlerAbandonedAtShutdown").Should().ContainSingle().Subject;
            (abandoned.EventId.Id, abandoned.Level, abandoned.Value("JobId"), abandoned.Value("Attempt"), abandoned.Value("Node"), abandoned.Value("Outcome"))
                .Should().Be((2088, LogLevel.Warning, (object?)id, (object?)1, (object?)node.Id, (object?)"handed back"));
            store.Inner.History(id).Single(t => t.Reason == JobTransitionReason.Claimed).Detachment.Should().Be(AttemptDetachment.Abandoned);
            store.Inner.History(id)[^1].Detachment.Should().BeNull();
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Theory]
    [Trait("Req", "REQ-191")]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-138")]
    [InlineData(TimeoutBehaviour.ThrowsBeforeItsTokenCallbackEnds, false)]
    [InlineData(TimeoutBehaviour.ReturnsWhenSignalled, true)]
    [InlineData(TimeoutBehaviour.ThrowsWhenSignalled, true)]
    public async Task HandlerThatEndedBeforeTheStepThatWouldAbandonIt_IsNeitherWarnedAboutNorRecorded(TimeoutBehaviour behaviour, bool timesOut)
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        var configuration = ShutdownTesting.ShutdownTimeout(5);
        configuration["Bellhop:TimeoutGracePeriod"] = "00:00:05";
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: configuration);
        var id = store.Insert(1, behaviour, timesOut ? _oneMinute : null);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1) && (timesOut || log.Run(1).IsHoldingTheSignal), "the handler started");
            if (timesOut)
            {
                await node.AdvanceToAsync(JobNode.Start + _oneMinute);
                await Eventually.Async(() => store.Inner.Job(id).State != JobState.Processing, "the run ended within its grace period");
                await node.AdvanceToAsync(JobNode.Start + _oneMinute + _fiveSeconds);
            }
            else
            {
                var (stop, stoppedAt) = await node.BeginStopAsync();
                await node.AdvanceToAsync(stoppedAt + _fiveSeconds);
                await Eventually.Async(() => log.Run(1).HasEnded, "the handler threw for the shutdown");
                await TimeoutTesting.SettleAsync();
                log.Run(1).Release();
                await stop.StoppedAsync();
            }

            await TimeoutTesting.SettleAsync();

            store.Inner.Job(id).State.Should().NotBe(JobState.Processing);
            store.Inner.History(id).Should().OnlyContain(t => t.Detachment == null);
            node.Logs.Entries.Should().NotContain(e => e.EventId.Id == 2088 || e.EventId.Id == 2089 || e.EventId.Id == 2092);
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-191")]
    [Trait("Req", "INV-128")]
    [Trait("Req", "INV-106")]
    [Trait("Req", "REQ-123")]
    public async Task HandlerWhoseRenewalIsRefused_WhileItStillRuns_IsWarnedAboutAndRecordedAsLeaseLost_AndItsSlotComesBackAtOnce()
    {
        var log = new TimeoutLog();
        var storeClock = new ManualClock(JobNode.Start);
        var store = new ObservedStore(new InMemoryJobStore(storeClock));
        await using var node = ShutdownTesting.CreateWorker(store, log, configure: b => b.AddWorker(o => o.Concurrency = 1));
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");

            // The node's lease ends by the store's clock, another node takes the job back and claims it again.
            storeClock.Now = JobNode.Start.AddSeconds(61);
            await store.Inner.RecoverExpiredLeasesAsync(10, "node-b", Ct);
            var stolen = await store.Inner.ClaimJobAsync(new JobClaim("node-b", ["default"], ["TimeoutJob"], _oneMinute), Ct);
            stolen.Should().NotBeNull();
            await node.RunUntilAsync(() => node.Logged("HandlerLostLease").Count == 1, "the node's renewal was refused", _renewalInterval);

            var lost = node.Logged("HandlerLostLease").Single();
            (lost.EventId.Id, lost.Level, lost.Value("JobId"), lost.Value("Attempt"), lost.Value("Node"))
                .Should().Be((2089, LogLevel.Warning, (object?)id, (object?)1, (object?)node.Id));
            store.Inner.History(id).Where(t => t.Reason == JobTransitionReason.Claimed).Select(t => t.Detachment)
                .Should().Equal([AttemptDetachment.LeaseLost, null], "only the lost attempt is recorded");
            (store.Inner.Job(id).State, store.Inner.Job(id).LeaseOwner).Should().Be((JobState.Processing, "node-b"), "the record changes nothing else");

            var lostAt = node.Clock.GetUtcNow();
            ((InMemoryJobStore)store.Inner).InsertTimeoutJob(2, TimeoutBehaviour.Returns, ShutdownTesting.NoTimeout);
            await node.RunUntilAsync(() => log.HasStarted(2), "the node's one slot ran the next job");

            node.Clock.GetUtcNow().Should().BeOnOrBefore(lostAt + (2 * node.PollInterval), "the slot came back when the renewal was refused");
            log.Run(1).HasEnded.Should().BeFalse("the lease-lost handler runs on outside the node's limit");
            node.Logged("HandlerAbandoned").Should().BeEmpty("the handler was not given up for its timeout");
            for (var i = 0; i < 3; i++)
            {
                node.Clock.Advance(_renewalInterval);
                await TimeoutTesting.SettleAsync();
            }

            node.Logged("HandlerLostLease").Should().ContainSingle("a refused renewal ends the run's renewals, so it is warned about once");
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-191")]
    [Trait("Req", "INV-128")]
    [Trait("Req", "REQ-138")]
    public async Task LeaseLostHandler_ThatThenOutlivesItsTimeout_IsWarnedAboutOnce_AsLeaseLost()
    {
        var log = new TimeoutLog();
        var storeClock = new ManualClock(JobNode.Start);
        var store = new ObservedStore(new InMemoryJobStore(storeClock));
        await using var node = ShutdownTesting.CreateWorker(store, log, configuration: Grace(5));
        var timeout = TimeSpan.FromMinutes(2);
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken, timeout);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            storeClock.Now = JobNode.Start.AddSeconds(61);
            await store.Inner.RecoverExpiredLeasesAsync(10, "node-b", Ct);
            (await store.Inner.ClaimJobAsync(new JobClaim("node-b", ["default"], ["TimeoutJob"], _oneMinute), Ct)).Should().NotBeNull();
            await node.RunUntilAsync(() => node.Logged("HandlerLostLease").Count == 1, "the node's renewal was refused", _renewalInterval);

            await node.AdvanceToAsync(JobNode.Start + timeout);
            await Eventually.Async(() => node.Timers!.StartsOf(_fiveSeconds).Count > 0, "the grace period started");
            await node.AdvanceToAsync(JobNode.Start + timeout + _fiveSeconds);
            await Eventually.Async(() => node.Logged("JobCompletionRefused").Count == 1, "the stale run's timeout write was refused");

            WarningsFor(node, id).Should().Equal([2089], "the node gave the handler up once, when its renewal was refused");
            store.Inner.History(id).Where(t => t.Reason == JobTransitionReason.Claimed).Select(t => t.Detachment)
                .Should().Equal([AttemptDetachment.LeaseLost, null]);
            log.Run(1).HasEnded.Should().BeFalse();
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-191")]
    [Trait("Req", "INV-128")]
    public async Task RefusedRenewal_OfAJobNoLongerStored_IsOnlyWarnedAbout()
    {
        var log = new TimeoutLog();
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = ShutdownTesting.CreateWorker(store, log, configure: b => b.AddWorker(o => o.Concurrency = 1));
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken);
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");

            ((InMemoryJobStore)store.Inner).RemoveForTest(id).Should().BeTrue();
            await node.RunUntilAsync(() => node.Logged("HandlerLostLease").Count == 1, "the node's renewal was refused", _renewalInterval);
            var lostAt = node.Clock.GetUtcNow();
            ((InMemoryJobStore)store.Inner).InsertTimeoutJob(2, TimeoutBehaviour.Returns, ShutdownTesting.NoTimeout);
            await node.RunUntilAsync(() => log.HasStarted(2), "the node's one slot ran the next job");

            node.Clock.GetUtcNow().Should().BeOnOrBefore(lostAt + (2 * node.PollInterval), "the slot came back when the renewal was refused");

            node.Logged("HandlerLostLease").Single().Value("JobId").Should().Be(id);
            node.Logged("DetachmentNotRecorded").Should().BeEmpty("there is no attempt left to record, which is not a failure");
            (await store.Inner.GetJobAsync(id, Ct)).Should().BeNull();
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-191")]
    [Trait("Req", "NFR-51")]
    public async Task RecordThatFails_IsLogged_AndTheAttemptStillEndsAsItWould()
    {
        var log = new TimeoutLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = ShutdownTesting.CreateWorker(store, log, storeClock, configuration: Grace(5));
        var id = store.Insert(1, TimeoutBehaviour.IgnoresToken, _oneMinute);
        var failure = new IOException("the store is down");
        store.DetachmentRecordFailure = failure;
        try
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => log.HasStarted(1), "the handler started");
            await node.AdvanceToAsync(JobNode.Start + _oneMinute);
            await Eventually.Async(() => node.Timers!.StartsOf(_fiveSeconds).Count > 0, "the grace period started");
            await node.AdvanceToAsync(JobNode.Start + _oneMinute + _fiveSeconds);
            await Eventually.Async(() => store.Inner.Job(id).State == JobState.Failed, "the attempt failed for its timeout");

            var entry = node.Logged("DetachmentNotRecorded").Should().ContainSingle().Subject;
            (entry.EventId.Id, entry.Level, entry.Value("JobId"), entry.Value("Detachment"), entry.Exception)
                .Should().Be((2099, LogLevel.Warning, (object?)id, (object?)AttemptDetachment.Abandoned, (Exception?)failure));
            node.Logged("HandlerAbandoned").Should().ContainSingle("the warning is still written");
            store.Inner.History(id).Should().OnlyContain(t => t.Detachment == null);
            store.Inner.History(id)[^1].Reason.Should().Be(JobTransitionReason.Timeout);
        }
        finally
        {
            log.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-191")]
    [Trait("Req", "REQ-138")]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "INV-128")]
    public async Task Property_EveryHandlerGivenUpWhileStillRunning_IsWarnedAboutAndRecordedOnce_AndNothingElseIs()
    {
        var causes = Enum.GetValues<Cause>();
        await RandomCases.ForAllAsync(4, async random =>
        {
            // A store whose clock stands still, so no lease ends and no retry comes due by the store's time.
            var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
            var inner = (InMemoryJobStore)store.Inner;
            var tokens = new ConcurrentDictionary<JobId, string>();
            store.OnClaim = claimed =>
            {
                if (claimed is not null)
                {
                    tokens[claimed.Job.Id] = claimed.LeaseToken;
                }
            };
            var cases = new Dictionary<JobId, (int Number, Cause Cause, bool Requested)>();
            for (var n = 0; n < 10; n++)
            {
                var cause = random.Pick(causes);
                var (behaviour, timeout) = cause switch
                {
                    Cause.Returns => (TimeoutBehaviour.Returns, ShutdownTesting.NoTimeout),
                    Cause.ReturnsWithinItsGracePeriod => (TimeoutBehaviour.ReturnsWhenSignalled, OneMinute: _oneMinute),
                    Cause.AbandonedAfterItsTimeout => (TimeoutBehaviour.IgnoresToken, OneMinute: _oneMinute),
                    _ => (TimeoutBehaviour.IgnoresToken, ShutdownTesting.NoTimeout),
                };
                var id = inner.InsertTimeoutJob(n, behaviour, timeout, maxAttempts: random.Next(1, 4));
                cases[id] = (n, cause, cause is Cause.AbandonedAfterItsTimeout or Cause.AbandonedAtShutdown && random.Chance());
            }

            var log = new TimeoutLog();
            var configuration = ShutdownTesting.ShutdownTimeout(5);
            configuration["Bellhop:TimeoutGracePeriod"] = "00:00:05";
            await using var node = ShutdownTesting.CreateWorker(
                store, log, configure: b => b.AddWorker(o => o.Concurrency = cases.Count), configuration: configuration);
            try
            {
                await node.Host.StartAsync(Ct);
                await Eventually.Async(() => cases.Values.All(c => log.HasStarted(c.Number)), "every handler started");
                foreach (var (id, c) in cases)
                {
                    if (c.Requested)
                    {
                        await node.Client.CancelAsync(id, Ct);
                    }
                    else if (c.Cause == Cause.LostItsLease)
                    {
                        // Another node ended the job under the run's token, so the run's next renewal is refused.
                        (await inner.MarkJobSucceededAsync(id, tokens[id], "node-b", null, Ct)).Should().NotBeNull();
                    }
                }

                await node.AdvanceToAsync(JobNode.Start + _oneMinute + _fiveSeconds);
                await node.RunUntilAsync(
                    () => cases.All(c => c.Value.Cause switch
                    {
                        Cause.LostItsLease => node.Logged("HandlerLostLease").Any(e => Equals(e.Value("JobId"), c.Key)),
                        Cause.AbandonedAtShutdown => true,
                        _ => inner.Job(c.Key).State != JobState.Processing,
                    }),
                    "every run not left to the shutdown was settled");
                var (stop, stoppedAt) = await node.BeginStopAsync();
                await node.AdvanceToAsync(stoppedAt + _fiveSeconds);
                await stop.StoppedAsync();

                foreach (var (id, c) in cases)
                {
                    AttemptDetachment? expected = c.Cause switch
                    {
                        Cause.AbandonedAfterItsTimeout or Cause.AbandonedAtShutdown => AttemptDetachment.Abandoned,
                        Cause.LostItsLease => AttemptDetachment.LeaseLost,
                        _ => null,
                    };
                    inner.History(id).Single(t => t.Reason == JobTransitionReason.Claimed).Detachment.Should().Be(expected, $"{c}");
                    inner.History(id).Where(t => t.Reason != JobTransitionReason.Claimed).Should().OnlyContain(t => t.Detachment == null, $"{c}");
                    WarningsFor(node, id).Should().Equal(
                        c.Cause switch
                        {
                            Cause.AbandonedAfterItsTimeout => [2092],
                            Cause.AbandonedAtShutdown => [2088],
                            Cause.LostItsLease => [2089],
                            _ => [],
                        },
                        $"{c}");
                }

                node.Logged("DetachmentNotRecorded").Should().BeEmpty();
            }
            finally
            {
                log.ReleaseAll();
            }
        });
    }

    private static int[] WarningsFor(JobNode node, JobId id) =>
        [.. node.Logs.Entries.Where(e => e.EventId.Id is 2088 or 2089 or 2092 && Equals(e.Value("JobId"), id)).Select(e => e.EventId.Id)];

    private static Dictionary<string, string?> Grace(int seconds) =>
        new() { ["Bellhop:TimeoutGracePeriod"] = TimeSpan.FromSeconds(seconds).ToString("c", CultureInfo.InvariantCulture) };
}
