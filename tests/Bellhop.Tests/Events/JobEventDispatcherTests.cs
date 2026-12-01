using Bellhop.Events;
using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Events;

/// <summary>
/// How the dispatcher hands a dead-letter to the node's alerts duty: after it wakes the job's completion waits and before
/// it raises the observers. A hand-off that throws changes neither and never reaches the caller; it is logged with the
/// job's id, and the next dead-letter resolves the duty again. The tests build the dispatcher over an alerts node that
/// holds the notification lease, with a service provider that fails the duty's first resolution.
/// </summary>
public sealed class JobEventDispatcherTests
{
    [Fact]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "INV-136")]
    public async Task ADeadLetterWhoseHandOffToTheAlertsThrows_DoesNotThrow_WakesTheJobsWaitsFirst_RaisesTheObservers_AndLogsTheJobsId()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await StartObservedAsync(lifecycle, webhook);
        var id = new JobId("job-dead");
        var completions = new JobCompletions();
        using var watch = completions.Start(id);
        (bool Woken, int Observed)? atHandOff = null;
        var services = new DutyFailingOnce(node.Node.Host.Services, () => atHandOff = (watch.Signalled.IsCompleted, node.Observer().DeadLettered.Count));
        var dispatcher = Dispatcher(node, services, completions);

        await dispatcher.DeadLetteredAsync(Event(node, id), TestContext.Current.CancellationToken);

        atHandOff.Should().Be((true, 0), "the waits are woken before the hand-off, and the observers raised after it");
        watch.Signalled.IsCompleted.Should().BeTrue();
        node.Observer().DeadLettered.Should().Equal(id);
        var logged = node.Logged("NotificationDeadLetterNotQueued").Should().ContainSingle().Subject;
        (logged.EventId.Id, logged.Level, logged.Value("JobId")).Should().Be((2056, LogLevel.Warning, (object?)id));
        logged.Exception.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be(DutyFailingOnce.Failure);
        node.Queued().Should().BeEmpty("the duty was never reached, so nothing was queued");
    }

    [Fact]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-12")]
    public async Task AfterTheAlertsDutyFailedToResolve_TheNextDeadLetterResolvesItAgain_AndIsQueued_AndFired()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await StartObservedAsync(lifecycle, webhook);
        var (lost, queued) = (new JobId("job-lost"), new JobId("job-queued"));
        var services = new DutyFailingOnce(node.Node.Host.Services);
        var dispatcher = Dispatcher(node, services, new JobCompletions());

        await dispatcher.DeadLetteredAsync(Event(node, lost), TestContext.Current.CancellationToken);
        await dispatcher.DeadLetteredAsync(Event(node, queued), TestContext.Current.CancellationToken);

        services.DutyResolutions.Should().Be(2, "a failed resolution is not kept, so the second dead-letter asked again");
        node.Logged("NotificationDeadLetterNotQueued").Should().ContainSingle().Which.Value("JobId").Should().Be(lost);
        node.Queued().Should().Equal(queued);
        node.Observer().DeadLettered.Should().Equal(lost, queued);

        await lifecycle.RunPassesAsync(1);

        lifecycle.DeliveriesFor(queued).Should().ContainSingle().Which.Rule.Should().Be(DeadLetterAlerts.Rule);
        lifecycle.DeliveriesFor(lost).Should().BeEmpty("the dead-letter whose hand-off failed was never queued");
    }

    private static Task<LifecycleNode> StartObservedAsync(AlertsLifecycle lifecycle, LifecycleWebhook webhook) =>
        lifecycle.StartNodeAsync(DeadLetterAlerts.Alerts(webhook), configure: b =>
        {
            b.Services.AddSingleton<DeadLetterObserver>();
            b.Services.AddSingleton<IJobEvents>(s => s.GetRequiredService<DeadLetterObserver>());
        });

    private static JobEventDispatcher Dispatcher(LifecycleNode node, IServiceProvider services, JobCompletions completions)
    {
        var host = node.Node.Host.Services;
        return new JobEventDispatcher(
            services, host.GetRequiredService<IServiceScopeFactory>(), new JobContextAccessor(), completions, host.GetRequiredService<ILogger<JobEventDispatcher>>());
    }

    private static JobEvent Event(LifecycleNode node, JobId id) =>
        new() { JobId = id, JobName = "sync-crm", Queue = "default", Attempt = 1, Node = node.Id };

    /// <summary>The node's services, except that the alerts duty's first resolution throws, after calling <paramref name="onFailure"/>.</summary>
    private sealed class DutyFailingOnce(IServiceProvider inner, Action? onFailure = null) : IServiceProvider
    {
        public const string Failure = "The alerts duty could not be built.";

        private int _resolutions;

        public int DutyResolutions => Volatile.Read(ref _resolutions);

        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(NotificationDuty) && Interlocked.Increment(ref _resolutions) == 1)
            {
                onFailure?.Invoke();
                throw new InvalidOperationException(Failure);
            }

            return inner.GetService(serviceType);
        }
    }
}
