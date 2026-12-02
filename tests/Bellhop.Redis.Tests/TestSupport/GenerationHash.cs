using System.Globalization;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>A namespace's generation hash as the server holds it: each field null when the hash has none.</summary>
/// <param name="Marker">The marker's value.</param>
/// <param name="Reconciling">The value being reconciled, equal to the marker while it is flagged.</param>
/// <param name="LastReset">When the marker was last replaced, or first written.</param>
internal sealed record GenerationHash(long? Marker, long? Reconciling, long? LastReset)
{
    /// <summary>The hash holds no marker.</summary>
    public bool IsMissing => Marker is null;

    /// <summary>The marker is flagged as reconciling.</summary>
    public bool IsFlagged => Marker is { } marker && Reconciling == marker;

    public static async Task<GenerationHash> ReadAsync(IDatabase database, RedisKey key)
    {
        var fields = await database.HashGetAsync(key, ["marker", "reconciling", "last-reset"]);
        return new GenerationHash(Value(fields[0]), Value(fields[1]), Value(fields[2]));
    }

    private static long? Value(RedisValue field) => field.IsNull ? null : long.Parse((string)field!, CultureInfo.InvariantCulture);
}
