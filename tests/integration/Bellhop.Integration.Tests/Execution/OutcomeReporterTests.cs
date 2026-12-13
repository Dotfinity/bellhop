using System.Collections.Concurrent;
using Bellhop.Events;
using Bellhop.Execution;
using Bellhop.Health;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Execution;

/// <summary>
/// What follows an outcome write, on a worker and in Inline execution alike: the log line on the caller's own logger,
/// the health signal, then the job's event, then the continuations the write released.
/// </summary>
public sealed class OutcomeReporterTests
{
    private const string _category = "Caller";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "TECH-27")]
    public async Task ReportSucceeded_LogsOnTheCallersLogger_ThenRaisesOnSucceeded_ThenReportsTheContinuations()
    {
        await using var node = await StartedAsync();
        var probe = node.Host.Services.GetRequiredService<Probe>();
        var job = Job("parent", JobState.Succeeded);

        await Reporter(node).ReportSucceededAsync(Logger(node), job, null, Resolved(), Ct);

        probe.Heard.Should().Equal(
            ("OnSucceeded", "parent", "JobSucceeded"),
            ("OnCancelled", "child", "JobSucceeded,ContinuationCancelled"));
        node.Logged("JobSucceeded").Should().ContainSingle().Which.Category.Should().Be(_category);
    }

    [Fact]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "TECH-27")]
    public async Task ReportFailed_WithADelay_LogsTheRetryOnTheCallersLogger_ThenRaisesOnFailed_ThenReportsTheContinuations()
    {
        await using var node = await StartedAsync();
        var probe = node.Host.Services.GetRequiredService<Probe>();
        var job = Job("parent", JobState.Failed);

        await Reporter(node).ReportFailedAsync(
            Logger(node), job, new IOException("down"), new RetryVerdict(TimeSpan.FromSeconds(5), JobTransitionReason.Failed), Resolved(), Ct);

        probe.Heard.Should().Equal(
            ("OnFailed", "parent", "JobRetryScheduled"),
            ("OnCancelled", "child", "JobRetryScheduled,ContinuationCancelled"));
        node.Logged("JobRetryScheduled").Should().ContainSingle().Which.Category.Should().Be(_category);
        probe.DeadLettersExceeded.Should().Equal(false, false);
    }

    [Fact]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "TECH-27")]
    public async Task ReportFailed_WithNoDelay_LogsTheDeadLetterOnTheCallersLogger_CountsIt_ThenRaisesOnDeadLettered_ThenReportsTheContinuations()
    {
        await using var node = await StartedAsync();
        var probe = node.Host.Services.GetRequiredService<Probe>();
        var job = Job("parent", JobState.DeadLettered);

        await Reporter(node).ReportFailedAsync(
            Logger(node), job, new IOException("down"), new RetryVerdict(null, JobTransitionReason.AttemptsExhausted), Resolved(), Ct);

        probe.Heard.Should().Equal(
            ("OnDeadLettered", "parent", "JobDeadLettered"),
            ("OnCancelled", "child", "JobDeadLettered,ContinuationCancelled"));
        node.Logged("JobDeadLettered").Should().ContainSingle().Which.Category.Should().Be(_category);
        probe.DeadLettersExceeded.Should().Equal(true, true);
    }

    [Fact]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "TECH-27")]
    public async Task ReportCancelled_LogsTheEndingOnTheCallersLogger_ThenRaisesOnCancelled_ThenReportsTheContinuations()
    {
        await using var node = await StartedAsync();
        var probe = node.Host.Services.GetRequiredService<Probe>();
        var job = Job("parent", JobState.Cancelled);

        await Reporter(node).ReportCancelledAsync(Logger(node), job, null, "threw OperationCanceledException", Resolved(), Ct);

        probe.Heard.Should().Equal(
            ("OnCancelled", "parent", "RequestedCancellationDone"),
            ("OnCancelled", "child", "RequestedCancellationDone,ContinuationCancelled"));
        node.Logged("RequestedCancellationDone").Should().ContainSingle().Which.Message.Should().Contain("threw OperationCanceledException");
        node.Logged("RequestedCancellationDone").Single().Category.Should().Be(_category);
    }

    /// <summary>
    /// A worker node that claims nothing, whose observer notes, at each event, what had been logged and whether health had
    /// counted a dead letter.
    /// </summary>
    private static async Task<JobNode> StartedAsync()
    {
        var probe = new Probe();
        var node = await JobNode.StartAsync(
            new InMemoryJobStore(new ManualClock(JobNode.Start)),
            worker: true,
            claims: false,
            configure: b =>
            {
                b.Configure(o => o.DeadLetterGrowthThreshold = 0);
                b.Services.AddSingleton(probe);
                b.Services.AddScoped<IJobEvents, ProbingObserver>();
            });
        var health = node.Host.Services.GetRequiredService<HealthSignals>();
        probe.Read = () => ([.. node.Logs.Entries.Where(e => e.Category == _category || e.Category.EndsWith(nameof(ContinuationReporter), StringComparison.Ordinal))
            .Select(e => e.EventId.Name)], health.DeadLettersExceeded());
        return node;
    }

    private static OutcomeReporter Reporter(JobNode node) => node.Host.Services.GetRequiredService<OutcomeReporter>();

    private static ILogger Logger(JobNode node) => node.Host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(_category);

    private static ResolvedContinuations Resolved() => new([Job("child", JobState.Cancelled)]);

    private static JobInfo Job(string name, JobState state) => new()
    {
        Id = new JobId(name),
        Name = name,
        State = state,
        Queue = "default",
        Payload = "{}",
        CreatedAt = JobNode.Start,
        Attempt = 1,
        MaxAttempts = 3,
    };

    /// <summary>What the observer heard, in order, each with the log lines written before it.</summary>
    private sealed class Probe
    {
        public Func<(string?[] Logged, bool DeadLettersExceeded)> Read { get; set; } = () => ([], false);

        /// <summary>Each event, with the names of the lines logged before it, comma-separated.</summary>
        public ConcurrentQueue<(string Event, string Job, string LoggedBefore)> Heard { get; } = new();

        public ConcurrentQueue<bool> DeadLettersExceeded { get; } = new();

        public Task Hear(string name, JobEvent jobEvent)
        {
            var (logged, deadLettersExceeded) = Read();
            Heard.Enqueue((name, jobEvent.JobName, string.Join(',', logged)));
            DeadLettersExceeded.Enqueue(deadLettersExceeded);
            return Task.CompletedTask;
        }
    }

    private sealed class ProbingObserver(Probe probe) : IJobEvents
    {
        public Task OnSucceeded(JobEvent jobEvent, CancellationToken ct) => probe.Hear(nameof(OnSucceeded), jobEvent);

        public Task OnFailed(JobEvent jobEvent, CancellationToken ct) => probe.Hear(nameof(OnFailed), jobEvent);

        public Task OnDeadLettered(JobEvent jobEvent, CancellationToken ct) => probe.Hear(nameof(OnDeadLettered), jobEvent);

        public Task OnCancelled(JobEvent jobEvent, CancellationToken ct) => probe.Hear(nameof(OnCancelled), jobEvent);
    }
}
