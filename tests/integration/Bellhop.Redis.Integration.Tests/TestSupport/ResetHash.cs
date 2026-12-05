using System.Globalization;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>A namespace's reset record as the server holds it: each field null when the hash has none.</summary>
/// <param name="State">"unacknowledged" or "acknowledged".</param>
/// <param name="Reset">The marker value the replacement wrote.</param>
/// <param name="AcknowledgedAt">The call's time of the acknowledgement.</param>
internal sealed record ResetHash(string? State, long? Reset, long? AcknowledgedAt)
{
    /// <summary>No record: the hash does not exist.</summary>
    public static ResetHash None { get; } = new(null, null, null);

    /// <summary>The reset recorded as unacknowledged, as the generation part and a check write it.</summary>
    public static ResetHash Unacknowledged(long reset) => new("unacknowledged", reset, null);

    public static async Task<ResetHash> ReadAsync(IDatabase database, RedisKey key)
    {
        var fields = await database.HashGetAsync(key, ["state", "reset", "acknowledged-at"]);
        return new ResetHash((string?)fields[0], Value(fields[1]), Value(fields[2]));
    }

    private static long? Value(RedisValue field) => field.IsNull ? null : long.Parse((string)field!, CultureInfo.InvariantCulture);
}
