using Bellhop.Execution;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Nodes;

/// <summary>
/// Each of the node's loops, the claim loop, the five background duties, the sampler and the alerts' duty and sender,
/// stopped twice at once or disposed before or while it stops, in the orders a host can make those calls: each ends its
/// loop once, and none throws.
/// </summary>
public sealed class WorkerLoopStopTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Loops() =>
    [
        nameof(PromotionDuty),
        nameof(LeaseRecoveryDuty),
        nameof(HeartbeatDuty),
        nameof(RetentionCleanupDuty),
        nameof(RecurringTriggerDuty),
        nameof(ClaimLoop),
        nameof(NodeSampler),
        nameof(NotificationSender),
        nameof(NotificationDuty),
    ];

    [Theory]
    [MemberData(nameof(Loops))]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-29")]
    public async Task LoopDisposedBeforeItIsStopped_Ends_AndItsStopReturnsWithoutThrowing(string name)
    {
        await using var node = await StartedAsync(name);
        var loop = await RunningAsync(node, name);

        loop.Instance.Dispose();
        var stop = () => loop.StopAsync(Ct);

        await stop.Should().NotThrowAsync();
        await ShouldHaveEndedAsync(node, loop);
    }

    [Theory]
    [MemberData(nameof(Loops))]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-29")]
    public async Task LoopDisposedWhileItStops_Ends_AndTheStopReturnsWithoutThrowing(string name)
    {
        await using var node = await StartedAsync(name);
        var loop = await RunningAsync(node, name);

        var stopping = loop.StopAsync(Ct);
        loop.Instance.Dispose();
        var stop = () => stopping;

        // A source disposed before the stop's callbacks have run drops them, and the stop would wait for ever.
        await Eventually.Async(() => stopping.IsCompleted, "the stop ended");
        await stop.Should().NotThrowAsync();
        await ShouldHaveEndedAsync(node, loop);
    }

    [Theory]
    [MemberData(nameof(Loops))]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-29")]
    public async Task LoopStoppedTwiceAtOnce_Ends_AndBothStopsReturnWithoutThrowing_AsDoesALaterOne(string name)
    {
        await using var node = await StartedAsync(name);
        var loop = await RunningAsync(node, name);

        var stops = () => Task.WhenAll(loop.StopAsync(Ct), loop.StopAsync(Ct));
        var later = () => loop.StopAsync(Ct);

        await stops.Should().NotThrowAsync();
        await later.Should().NotThrowAsync();
        await ShouldHaveEndedAsync(node, loop);
    }

    /// <summary>A worker node that claims nothing; with a notification rule for the alerts' loops, which run only with one.</summary>
    private static Task<JobNode> StartedAsync(string name) =>
        JobNode.StartAsync(
            new InMemoryJobStore(new ManualClock(JobNode.Start)),
            worker: true,
            claims: false,
            configure: name is nameof(NotificationSender) or nameof(NotificationDuty)
                ? b => b.AddAlerts(a => a.AddRule(NotificationStoreChecks.Rule("dead-letters")))
                : null);

    /// <summary>The loop, once it has called the store, so the test stops one that has run.</summary>
    private static async Task<Loop> RunningAsync(JobNode node, string name)
    {
        var loop = Of(node, name);
        await node.RunUntilAsync(() => loop.Calls() >= 1, $"the {name} called the store");
        return loop;
    }

    private static async Task ShouldHaveEndedAsync(JobNode node, Loop loop)
    {
        var calls = loop.Calls();
        for (var i = 0; i < 10; i++)
        {
            node.Clock.Advance(TimeSpan.FromHours(1));
            await Task.Delay(2, Ct);
        }

        loop.Calls().Should().Be(calls, "the loop has ended");
    }

    private static Loop Of(JobNode node, string name)
    {
        var services = node.Host.Services;
        var store = node.Store;
        switch (name)
        {
            case nameof(PromotionDuty):
            {
                var duty = services.GetRequiredService<PromotionDuty>();
                return new Loop(duty, duty.StopAsync, () => store.PromoteCalls);
            }

            case nameof(LeaseRecoveryDuty):
            {
                var duty = services.GetRequiredService<LeaseRecoveryDuty>();
                return new Loop(duty, duty.StopAsync, () => store.RecoverCalls);
            }

            case nameof(HeartbeatDuty):
            {
                var duty = services.GetRequiredService<HeartbeatDuty>();
                return new Loop(duty, duty.StopAsync, () => store.HeartbeatCalls);
            }

            case nameof(RetentionCleanupDuty):
            {
                var duty = services.GetRequiredService<RetentionCleanupDuty>();
                return new Loop(duty, duty.StopAsync, () => store.CleanupCalls);
            }

            case nameof(RecurringTriggerDuty):
            {
                var duty = services.GetRequiredService<RecurringTriggerDuty>();
                return new Loop(duty, duty.StopAsync, () => store.DueReads);
            }

            case nameof(ClaimLoop):
            {
                var claims = services.GetRequiredService<ClaimLoop>();
                return new Loop(claims, claims.DrainAsync, () => store.ClaimCalls);
            }

            case nameof(NodeSampler):
            {
                var sampler = services.GetRequiredService<NodeSampler>();
                return new Loop(sampler, sampler.StopAsync, () => store.SampleWrites);
            }

            case nameof(NotificationSender):
            {
                var sender = services.GetRequiredService<NotificationSender>();
                return new Loop(sender, sender.StopAsync, () => store.DueDeliveryReads);
            }

            case nameof(NotificationDuty):
            {
                var duty = services.GetRequiredService<NotificationDuty>();
                return new Loop(duty, duty.StopAsync, () => store.NotificationLeaseCalls);
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(name), name, "Not one of the node's loops.");
        }
    }

    /// <summary>One of the node's loops: what disposes it, what stops it, and the store calls it has made.</summary>
    private sealed record Loop(IDisposable Instance, Func<CancellationToken, Task> StopAsync, Func<int> Calls);
}
