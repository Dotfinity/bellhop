using System.Globalization;
using Bellhop.Storage;

namespace Bellhop.Tests.Nodes;

/// <summary>
/// The heartbeat duty on a store that pauses while it reconciles (<see cref="IReseedingStore"/>): each pass takes its
/// stamp before its heartbeat, and reports itself re-seeded only once its heartbeat was recorded and its recurring
/// reconcile pass returned, or threw only because the store refused jobs it could not add; a pass whose heartbeat failed,
/// or whose reconcile pass failed otherwise, an AggregateException from the store included, re-seeded nothing.
/// </summary>
public sealed class HeartbeatReseedTests
{
    [Fact]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-507")]
    public async Task EachPass_IsStampedBeforeItsHeartbeat_AndReportedReseeded_AfterTheHeartbeatAndTheReconcilePass()
    {
        var store = Store();
        await using var node = await JobNode.StartAsync(store.Observed, worker: true, present: _ => store);

        await node.RunHeartbeatsAsync();

        var passes = Passes(store);
        var complete = passes.Where(p => p.Calls.Contains("recurring read")).ToList();
        complete.Should().HaveCountGreaterThanOrEqualTo(2);
        complete.Should().AllSatisfy(p =>
        {
            p.Calls.Should().Contain("heartbeat").And.NotContain(c => c.EndsWith(" failed", StringComparison.Ordinal));
            p.Calls.IndexOf("heartbeat").Should().BeLessThan(p.Calls.IndexOf("recurring read"), "the stamp comes first, then the heartbeat, then the reconcile pass");
            p.Calls[^1].Should().Be($"reseeded {p.Pass}", "the pass reports its own stamp once the reconcile pass returned");
        });
    }

    [Fact]
    [Trait("Req", "REQ-509")]
    public async Task APassWhoseHeartbeatFailed_IsNeverReportedReseeded_AndOneThatRecordsItAgainIs()
    {
        var store = Store();
        await using var node = await JobNode.StartAsync(store.Observed, worker: true, present: _ => store);
        await node.RunHeartbeatsAsync();

        store.Observed.HeartbeatFailure = new TimeoutException("The store did not answer.");
        await node.RunHeartbeatsOrFailuresAsync();
        store.Observed.HeartbeatFailure = null;
        await node.RunHeartbeatsAsync();

        var passes = Passes(store);
        var failed = passes.Where(p => p.Calls.Contains("heartbeat failed")).ToList();
        failed.Should().NotBeEmpty().And.AllSatisfy(p => p.Calls.Should().NotContain(c => c.StartsWith("reseeded", StringComparison.Ordinal)));
        passes.SkipWhile(p => !p.Calls.Contains("heartbeat failed")).Where(p => p.Calls.Contains("recurring read") && !p.Calls.Contains("heartbeat failed"))
            .Should().NotBeEmpty().And.AllSatisfy(p => p.Calls[^1].Should().Be($"reseeded {p.Pass}"));
    }

    [Theory]
    [Trait("Req", "REQ-509")]
    [InlineData("the recurring jobs could not be read", false)]
    [InlineData("the store failed with an AggregateException of its own", false)]
    [InlineData("the store refused to add a declared job", true)]
    public async Task APassWhoseReconcilePassFailed_IsReseeded_OnlyWhenTheStoreRefusedJobsAndEveryOtherWasReconciled(string failure, bool reseeded)
    {
        var store = Store();
        await using var node = await JobNode.StartAsync(store.Observed, worker: true, present: _ => store);
        await node.RunHeartbeatsAsync();
        if (reseeded)
        {
            var hourly = (await store.Observed.GetRecurringJobsAsync(TestContext.Current.CancellationToken)).Single(j => j.Name == "hourly");
            (await store.Observed.WriteRecurringJobAsync(new RecurringJobWrite(hourly, null), "remover", TestContext.Current.CancellationToken))
                .Should().NotBeNull();
            store.Observed.BeforeRecurringWrite = name => name == "hourly"
                ? throw new InvalidOperationException("Another application's namespace holds the recurring job name \"hourly\".")
                : Task.CompletedTask;
        }
        else
        {
            var timeout = new TimeoutException("The store did not answer.");
            store.Observed.RecurringReadFailure = failure.Contains(nameof(AggregateException), StringComparison.Ordinal)
                ? new AggregateException("The store's reads failed.", timeout)
                : timeout;
        }

        var before = Passes(store).Count;
        await node.RunHeartbeatsAsync();

        var marker = reseeded ? "recurring add failed" : "recurring read failed";
        var failedPasses = Passes(store).Skip(before).Where(p => p.Calls.Contains(marker)).ToList();
        failedPasses.Should().NotBeEmpty(failure);
        failedPasses.Should().AllSatisfy(p =>
        {
            if (reseeded)
            {
                p.Calls[^1].Should().Be($"reseeded {p.Pass}", "every other job was reconciled; a refused one must not hold the store paused");
            }
            else
            {
                p.Calls.Should().NotContain(c => c.StartsWith("reseeded", StringComparison.Ordinal), "the pass reconciled nothing");
            }
        });
    }

    private static ReseedingStore Store() => new(new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))));

    /// <summary>
    /// The store's calls cut into heartbeat passes, each from its stamp to the next one, without the claims that the
    /// claim loop interleaves.
    /// </summary>
    private static List<(long Pass, List<string> Calls)> Passes(ReseedingStore store)
    {
        var passes = new List<(long Pass, List<string> Calls)>();
        foreach (var call in store.Calls.Where(c => c is not ("claim" or "claim failed")))
        {
            if (call.StartsWith("pass ", StringComparison.Ordinal))
            {
                passes.Add((long.Parse(call["pass ".Length..], CultureInfo.InvariantCulture), []));
            }
            else if (passes.Count > 0)
            {
                passes[^1].Calls.Add(call);
            }
        }

        return passes;
    }
}
