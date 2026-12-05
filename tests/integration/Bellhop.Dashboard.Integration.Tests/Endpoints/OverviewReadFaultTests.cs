using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// The overview's shared store read, when it fails after every request waiting for it has gone: its exception is still
/// observed, so the runtime reports no unobserved task exception for it once the read is collected.
/// </summary>
public sealed class OverviewReadFaultTests
{
    [Fact]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "NFR-11")]
    public async Task AReadThatFailsAfterEveryWaiterLeft_LeavesNoUnobservedTaskException()
    {
        var marker = $"read-failed-{Guid.NewGuid():N}";
        var control = $"nobody-observed-{Guid.NewGuid():N}";
        var unobserved = new ConcurrentQueue<string>();
        void Record(object? sender, UnobservedTaskExceptionEventArgs e) => unobserved.Enqueue(e.Exception.ToString());
        TaskScheduler.UnobservedTaskException += Record;
        try
        {
            var read = await FailAfterEveryWaiterLeftAsync(marker);

            // Off the stack the helper finished on, which would keep its locals, and so the read, alive.
            await Task.Yield();
            LeaveUnobserved(control);

            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            read.TryGetTarget(out _).Should().BeFalse("the failed read was collected, so an unobserved exception would have been reported");
            unobserved.Should().Contain(e => e.Contains(control, StringComparison.Ordinal), "the check sees an exception nobody observed");
            unobserved.Should().NotContain(e => e.Contains(marker, StringComparison.Ordinal), "the overview observes its failed read itself");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Record;
        }
    }

    /// <summary>
    /// A request starts the read and gives up waiting; then the read fails. Nothing of the overview is reachable once
    /// this returns, so a collection finalizes the failed read.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference<Task>> FailAfterEveryWaiterLeftAsync(string marker)
    {
        var clock = new FakeTimeProvider(OverviewApp.Start);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new ObservedStore(new InMemoryJobStore(clock)) { HoldJobCounts = hold.Task };
        var node = new NodeStore();
        node.Running(store);
        var overview = new DashboardOverview(TestApp.Path, node, clock, Options.Create(new BellhopOptions()), NullLogger.Instance, CancellationToken.None);

        using (var leaving = new CancellationTokenSource())
        {
            var waiter = overview.GetAsync(leaving.Token);
            await Eventually.Async(() => store.JobCountReads == 1, "the read reaches the store and waits there");
            await leaving.CancelAsync();
            await FluentActions.Awaiting(() => waiter).Should().ThrowAsync<OperationCanceledException>();
        }

        store.JobCountsFailure = new InvalidOperationException(marker);
        hold.SetResult();

        // Only to wait, without observing it, until the shared read has failed: the overview does not expose it.
        var reading = (Task)typeof(DashboardOverview).GetField("_reading", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(overview)!;
        await Eventually.Async(() => reading.IsCompleted, "the shared read has failed");
        reading.IsFaulted.Should().BeTrue();
        return new WeakReference<Task>(reading);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LeaveUnobserved(string marker) => _ = Task.FromException(new InvalidOperationException(marker));
}
