using System.Collections.Concurrent;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A store that pauses while it reconciles (<see cref="IReseedingStore"/>), over an <see cref="ObservedStore"/> whose
/// controls still apply: it records, in order, when the node said its worker starts, each pass stamp it handed out, each
/// heartbeat and claim that reached it, and each pass the node reported re-seeded.
/// </summary>
internal sealed class ReseedingStore(ObservedStore inner) : ForwardingJobStore(inner), IReseedingStore
{
    private long _passes;

    /// <summary>The store it passes calls to, whose failures and hooks the test controls.</summary>
    public ObservedStore Observed => inner;

    /// <summary>
    /// What reached the store, in order: "worker-starting", "pass N" for each stamp, "heartbeat", "recurring read",
    /// "recurring add" and "claim", each followed by "... failed" when it threw, and "reseeded N".
    /// </summary>
    public ConcurrentQueue<string> Calls { get; } = new();

    public void WorkerStarting() => Calls.Enqueue("worker-starting");

    public long ReseedPassStarting()
    {
        var pass = Interlocked.Increment(ref _passes);
        Calls.Enqueue($"pass {pass}");
        return pass;
    }

    public void Reseeded(long pass) => Calls.Enqueue($"reseeded {pass}");

    public override Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct) =>
        RecordAsync("heartbeat", () => base.RecordHeartbeatAsync(heartbeat, ct));

    public override Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(string? after, int? maxCount, CancellationToken ct) =>
        RecordAsync("recurring read", () => base.GetRecurringJobsAsync(after, maxCount, ct));

    public override Task<RecurringJobWriteResult?> WriteRecurringJobAsync(RecurringJobWrite write, string node, CancellationToken ct) =>
        write.Read is null
            ? RecordAsync("recurring add", () => base.WriteRecurringJobAsync(write, node, ct))
            : base.WriteRecurringJobAsync(write, node, ct);

    public override Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct)
    {
        Calls.Enqueue("claim");
        return base.ClaimJobAsync(claim, ct);
    }

    /// <summary>Records <paramref name="call"/>, and "<paramref name="call"/> failed" after it when it throws.</summary>
    private async Task RecordAsync(string call, Func<Task> run) => await RecordAsync(call, async () =>
    {
        await run();
        return true;
    });

    private async Task<T> RecordAsync<T>(string call, Func<Task<T>> run)
    {
        Calls.Enqueue(call);
        try
        {
            return await run();
        }
        catch
        {
            Calls.Enqueue($"{call} failed");
            throw;
        }
    }
}
