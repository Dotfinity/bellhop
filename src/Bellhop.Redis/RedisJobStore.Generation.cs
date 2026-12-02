using StackExchange.Redis;

namespace Bellhop.Redis;

// The generation marker: detecting a flush or a rollback, pausing claims and recurring occurrences while the node
// reconciles, and the worker's duties that end the pause and keep the marker moving forward.
internal sealed partial class RedisJobStore
{
    private const string ReconcilingReply = "RECONCILING";

    // The reply of a script that answered with its generation read alone.
    private static readonly RedisResult NoReply = RedisResult.Create(RedisValue.Null);

    /// <inheritdoc/>
    /// <remarks>From now on the store's scripts replace a missing or older marker, and its calls run the duties.</remarks>
    public void WorkerStarting() => _generation.WorkerStarting();

    /// <inheritdoc/>
    public long ReseedPassStarting() => _generation.ReseedPassStarting();

    /// <inheritdoc/>
    /// <remarks>
    /// The pass's heartbeat registered the node again, and, as every heartbeat while the store is reconciling does,
    /// recorded the namespace in the register of namespaces; its reconciliation wrote the code-defined recurring jobs the
    /// node declares.
    /// </remarks>
    public void Reseeded(long pass) => _generation.Reseeded(pass);

    /// <summary>Appends the generation part's arguments, which a script reads last: call it after every other argument.</summary>
    private void AddGeneration(ScriptCall call)
    {
        var (lastSeen, worker) = _generation.Arguments();
        call.Add(call.Key(_keys.Generation));
        call.Add(lastSeen);
        call.Add(worker);
    }

    /// <summary>
    /// Takes in the generation read a script answered with, {read, reply}, at the call's time; returns the read and the
    /// script's own reply, null when it gave none.
    /// </summary>
    private (RedisGenerationRead Read, RedisResult Reply) Observe(RedisResult reply, long now)
    {
        var parts = (RedisResult[])reply!;
        var read = RedisGenerationRead.From(parts[0]);
        if (_generation.Observe(read, now, _readiness.State == RedisStoreState.Reconciling))
        {
            _readiness.EnterReconciling();
        }

        return (read, parts.Length > 1 ? parts[1] : NoReply);
    }

    /// <summary>
    /// The worker's duties at the call's time: clears the flag once the node re-seeded and LeaseDuration has passed since
    /// its re-seeding started, which makes the store Ready; or, while Ready, advances a marker unchanged for
    /// RecurringReconcileInterval. Returns whether it ran a generation script. Another call already running them skips.
    /// </summary>
    private async Task<bool> RunGenerationDutiesAsync(IDatabaseAsync database, long now)
    {
        if (!_generation.IsWorker || !_generation.TryBeginDuty())
        {
            return false;
        }

        try
        {
            var state = _readiness.State;
            if (state == RedisStoreState.Reconciling && _generation.ClearDue(now) is { } due)
            {
                await RunGenerationAsync(database, now, "clear", due.Value).ConfigureAwait(false);
                if (_generation.Finished(due.Epoch) && _readiness.LeaveReconciling())
                {
                    RedisLog.StoreReconciled(_logger, _namespace, due.Value);
                }

                return true;
            }

            if (state == RedisStoreState.Ready && _generation.AdvanceDue(now) is { } seen)
            {
                await RunGenerationAsync(database, now, "advance", seen).ConfigureAwait(false);
                return true;
            }

            return false;
        }
        finally
        {
            _generation.EndDuty();
        }
    }

    /// <summary>Reads the marker with the generation script, which applies a reset, a first marker or a join.</summary>
    private Task ReadGenerationAsync(IDatabaseAsync database, long now) => RunGenerationAsync(database, now, "read", null);

    private async Task RunGenerationAsync(IDatabaseAsync database, long now, string mode, long? value)
    {
        var call = new ScriptCall();
        call.Add(mode);
        call.Add(value is { } given ? RedisText.Integer(given) : "");
        AddGeneration(call);
        Observe(await RedisScripts.Generation.EvaluateAsync(database, call.Keys, now, call.Arguments).ConfigureAwait(false), now);
    }

    private static bool IsReconciling(RedisResult reply) =>
        !reply.IsNull && reply.Resp2Type is ResultType.BulkString or ResultType.SimpleString && (string?)reply == ReconcilingReply;
}
