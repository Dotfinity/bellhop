using StackExchange.Redis;

namespace Bellhop.Redis;

// The reset record: the reset a worker detected, kept in the store until an operator acknowledges it.
internal sealed partial class RedisJobStore
{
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
}
