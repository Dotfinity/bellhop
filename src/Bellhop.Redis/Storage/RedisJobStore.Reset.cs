using System.Collections.Immutable;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Scripts;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

// The reset record: the reset a worker detected, kept in the store until an operator acknowledges it.
internal sealed partial class RedisJobStore
{
    private static readonly ImmutableArray<RedisValue> _resetFields = ["state", "reset", "acknowledged-at"];

    /// <inheritdoc/>
    /// <remarks>The namespace's reset record, which a worker's script writes in the same step as it replaces the marker.</remarks>
    public async Task<StoreReset?> ReadResetAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var fields = await database.HashGetAsync(_keys.Reset, [.. _resetFields]).ConfigureAwait(false);
        return fields[1].IsNull
            ? null
            : StoreResetOf(RedisText.ParseInteger((string)fields[1]!), fields[0] == "acknowledged", fields[2].IsNull ? null : RedisText.ParseInteger((string)fields[2]!));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The record holds the reset as microseconds by the server's clock, so a time between two microseconds names no
    /// recorded reset.
    /// </remarks>
    public async Task<StoreResetAcknowledgement> AcknowledgeResetAsync(DateTimeOffset resetAt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var microseconds = RedisText.Microseconds(resetAt);
        var named = RedisText.Time(microseconds) == resetAt ? RedisText.Integer(microseconds) : "";
        var record = await RunResetRecordAsync(database, now, "acknowledge", named).ConfigureAwait(false);
        var outcome = record.Answer switch
        {
            "acknowledged" => StoreResetAcknowledgementOutcome.Acknowledged,
            "already" => StoreResetAcknowledgementOutcome.AlreadyAcknowledged,
            "none" => StoreResetAcknowledgementOutcome.NoneRecorded,
            "other" => StoreResetAcknowledgementOutcome.AnotherRecorded,
            var other => throw new InvalidOperationException($"The reset-record script answered \"{other}\", which is no acknowledgement's outcome."),
        };

        return new StoreResetAcknowledgement(
            outcome, record.Reset is { } reset ? StoreResetOf(reset, record.Acknowledged, record.AcknowledgedAt) : null);
    }

    /// <summary>
    /// While this node remembers a reset it detected, checks the record after a heartbeat: writes it again when a loss no
    /// node detected took it, and forgets the reset once the record shows it acknowledged.
    /// </summary>
    private async Task CheckResetRecordAsync(IDatabaseAsync database, long now)
    {
        if (_generation.RememberedReset is not { } reset)
        {
            return;
        }

        var record = await RunResetRecordAsync(database, now, "check", RedisText.Integer(reset)).ConfigureAwait(false);
        var resetAt = RedisText.Time(reset);
        switch (record.Answer)
        {
            case "rewritten":
                RedisLog.StoreResetRecordRestored(_logger, _namespace, resetAt);
                break;

            // A reset detected since the read is kept.
            case "acknowledged" when _generation.ForgetReset(reset):
                RedisLog.StoreResetAcknowledged(_logger, _namespace, resetAt);
                break;
        }
    }

    private async Task<RedisResetRecord> RunResetRecordAsync(IDatabaseAsync database, long now, string mode, string reset) =>
        RedisResetRecord.From(await RedisScripts.ResetRecord.EvaluateAsync(database, [_keys.Reset], now, mode, reset).ConfigureAwait(false));

    private static StoreReset StoreResetOf(long reset, bool acknowledged, long? acknowledgedAt) =>
        new(RedisText.Time(reset), acknowledged, acknowledgedAt is { } at ? RedisText.Time(at) : null);
}
