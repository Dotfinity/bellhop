using System.Runtime.CompilerServices;
using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Logging;

/// <summary>
/// Once a run has ended, its capture keeps nothing of the job: it lets go of the masker that holds the job's [Sensitive]
/// values, as work the handler left running can keep the capture reachable through the job's log scope, and a line that
/// work writes still carries the job's scope properties but is not stored. In-memory store, fake clocks.
/// </summary>
public sealed class CaptureReleaseTests
{
    private const string _secret = "release-secret-41";
    private const string _onAWorker = "on a worker";
    private const string _inline = "inline";

    private static readonly string[] _scopeKeys = ["JobId", "JobName", "Attempt", "Queue", "CorrelationId"];

    // Only bounds a wait on an event that is due at once, so a broken build fails instead of hanging.
    private static readonly TimeSpan _within = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Runs => new() { _onAWorker, _inline };

    [Fact]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-165")]
    public async Task AClosedCapture_NoLongerHoldsTheMasker_SoTheJobsValuesAreNotKeptAliveByIt()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await store.CreateJobAsync(new NewJob("LogJob", "{}", "default", timeout: TimeSpan.FromDays(30)), "client", Ct);
        var claimed = (await store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["LogJob"], TimeSpan.FromMinutes(1)), Ct))!;
        var (capture, masker) = CaptureWithAMaskerOnlyItHolds(store, claimed);

        capture.Write(LogLevel.Information, "Billing.Export", "value " + _secret, null, static (text, _) => text);
        await capture.CloseAsync();
        Collect();

        masker.IsAlive.Should().BeFalse("the closed capture no longer references the masker, which holds the job's values");
        GC.KeepAlive(capture);
        (await store.GetJobLogAsync(claimed.Job.Id, Ct))!.Lines.Select(l => l.Message).Should().Equal(
            ["value ***"], "the line taken while open was masked");
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "NFR-56")]
    [MemberData(nameof(Runs))]
    public async Task ALineWrittenAfterTheRunByWorkTheHandlerLeftRunning_CarriesTheJobsScopeProperties_ButIsNotStored(string how)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var scoped = new ScopeCapturingLoggerProvider();
        var (release, written) = (NewGate(), NewGate());
        var script = new LogScript().On("lingering", (ctx, injected, ct) =>
        {
            LogLines.Text(ctx.Logger, "during the run");
            _ = Task.Run(async () =>
            {
                await release.Task;
                LogLines.Text(injected, "after the run");
                written.TrySetResult();
            }, CancellationToken.None);
            return Task.CompletedTask;
        });
        await using var node = await JobNode.StartAsync(store, worker: how == _onAWorker, configure: b =>
        {
            b.Services.AddLogging(logging => logging.AddProvider(scoped));
            if (how == _inline)
            {
                b.EnableInlineExecution();
            }

            b.AddLogJobs(script);
        });
        try
        {
            var id = (await node.Client.EnqueueAsync(new LogJob("lingering"), new EnqueueOptions { Timeout = TimeSpan.FromDays(30) }, Ct)).JobId;
            if (how == _onAWorker)
            {
                await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");
            }

            store.Job(id).State.Should().Be(JobState.Succeeded);
            release.SetResult();
            await written.Task.WaitAsync(_within, Ct);

            var job = store.Job(id);
            var expected = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["JobId"] = id.Value,
                ["JobName"] = "LogJob",
                ["Attempt"] = 1,
                ["Queue"] = "default",
                ["CorrelationId"] = job.CorrelationId,
            };
            var line = scoped.Entries.Should().ContainSingle(e => e.Message == "after the run", "the application's other providers receive it").Subject;
            foreach (var key in _scopeKeys)
            {
                line.Scope.Where(p => p.Key == key).Select(p => p.Value)
                    .Should().ContainSingle("the line carries {0} once", key).Which.Should().Be(expected[key], "the line carries its job's {0}", key);
            }

            (await store.GetJobLogAsync(id, Ct))!.Lines.Select(l => l.Message).Should().Equal(
                ["during the run"], "the run's capture closed before its outcome was written, so the later line is not stored");
        }
        finally
        {
            release.TrySetResult();
        }
    }

    /// <summary>
    /// A capture of the run whose masker is referenced by the capture alone, in a frame of its own so no local of the
    /// test keeps the masker alive.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (JobLogCapture Capture, WeakReference Masker) CaptureWithAMaskerOnlyItHolds(IJobStore store, ClaimedJob claimed)
    {
        var masker = new SensitiveValueMasker([_secret]);
        var capture = new JobLogCapture(
            store,
            claimed.Job.Id,
            claimed.LeaseToken,
            claimed.Job.Attempt,
            LogLevel.Information,
            limit: 64 * 1024,
            masker,
            new FakeTimeProvider(JobNode.Start),
            NullLogger.Instance);
        return (capture, new WeakReference(masker));
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
