using Bellhop.Redis.Keys;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Scripts;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

// The generation marker: detecting a flush or a rollback, pausing claims and recurring occurrences while the node
// reconciles, and the worker's duties that end the pause and keep the marker moving forward.
internal sealed partial class RedisJobStore
{
    private const string _reconcilingReply = "RECONCILING";

    // The reply of a script that answered with its generation read alone.
    private static readonly RedisResult _noReply = RedisResult.Create(RedisValue.Null);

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

    /// <summary>
    /// Appends the generation part's arguments, which a script reads last: call it after every other argument. The call
    /// keeps their stamp, which <see cref="EvaluateObservedAsync"/> judges the reply by.
    /// </summary>
    private void AddGeneration(ScriptCall call)
    {
        var stamp = _generation.Arguments();
        call.Add(call.Key(_keys.Generation));
        call.Add(call.Key(_keys.Reset));
        call.Add(stamp.Seen is { } seen ? RedisText.Integer(seen) : "");
        call.Add(stamp.Worker ? "1" : "");
        call.Generation = stamp;
    }

    /// <summary>
    /// Runs a script that reads the marker, with the call <see cref="AddGeneration"/> stamped, and takes in the generation
    /// read it answers with, {read, reply}, at the call's time; returns the read and the script's own reply, null when it
    /// gave none. The call counts as out from its sending until its reply is taken in or it fails. A reply that starts a
    /// reconciliation records the layout version again before the call returns.
    /// </summary>
    private async Task<(RedisGenerationRead Read, RedisResult Reply)> EvaluateObservedAsync(
        RedisScript script, IDatabaseAsync database, ScriptCall call, long now)
    {
        var stamp = call.Generation ?? throw new InvalidOperationException($"The call of the script {script.Name} has no generation arguments.");
        RedisGenerationRead read;
        RedisResult reply;
        bool started;
        _generation.Sending(stamp);
        try
        {
            var parts = (RedisResult[])(await script.EvaluateAsync(database, call.Keys, now, call.Arguments).ConfigureAwait(false))!;
            read = RedisGenerationRead.From(parts[0]);
            started = _generation.Observe(read, now, stamp);
            reply = parts.Length > 1 ? parts[1] : _noReply;
        }
        finally
        {
            _generation.Settled(stamp);
        }

        if (started)
        {
            await RestoreLayoutAsync(database, now).ConfigureAwait(false);
        }

        return (read, reply);
    }

    /// <summary>
    /// Records the layout version this node expects when the store hash holds none, once per reconciliation started on
    /// this node: a flush erases it with every other key, and until a start migrates again every node would report the
    /// store's schema as version 0, Unhealthy. A failure is logged, and the next duty, a claim's or a heartbeat's, runs
    /// it again.
    /// </summary>
    private async Task RestoreLayoutAsync(IDatabaseAsync database, long now)
    {
        if (_generation.LayoutRestoreDue() is not { } epoch)
        {
            return;
        }

        try
        {
            await RedisScripts.RestoreLayout.EvaluateAsync(database, [_keys.Store], now, LayoutMigrations.ExpectedVersion).ConfigureAwait(false);
            _generation.LayoutRestored(epoch);
        }
        catch (Exception exception)
        {
            // The call that started the reconciliation stands on its own reply; failing it would undo nothing.
            RedisLog.LayoutVersionNotRestored(_logger, _namespace, LayoutMigrations.ExpectedVersion, exception);
        }
    }

    /// <summary>
    /// The worker's duties at the call's time: clears the flag once the node re-seeded and LeaseDuration has passed since
    /// its re-seeding started, which makes the store Ready; or, while Ready, advances a marker unchanged for
    /// RecurringReconcileInterval. First it records the layout version again when the latest reconciliation's restore
    /// failed. Returns whether it ran a generation script. Another call already running them skips.
    /// </summary>
    private async Task<bool> RunGenerationDutiesAsync(IDatabaseAsync database, long now)
    {
        if (!_generation.IsWorker || !_generation.TryBeginDuty())
        {
            return false;
        }

        try
        {
            await RestoreLayoutAsync(database, now).ConfigureAwait(false);
            var state = _readiness.State;
            if (state == RedisStoreState.Reconciling && _generation.ClearDue(now) is { } due)
            {
                await RunGenerationAsync(database, now, "clear", due.Value).ConfigureAwait(false);
                _generation.Finish(due.Epoch);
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
        await EvaluateObservedAsync(RedisScripts.Generation, database, call, now).ConfigureAwait(false);
    }

    private static bool IsReconciling(RedisResult reply) =>
        !reply.IsNull && reply.Resp2Type is ResultType.BulkString or ResultType.SimpleString && (string?)reply == _reconcilingReply;
}
