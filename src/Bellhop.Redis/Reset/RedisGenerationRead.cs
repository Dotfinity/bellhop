using Bellhop.Redis.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Reset;

/// <summary>
/// The generation marker as a script read it (Scripts/Parts/generation.lua), with what the script wrote in the same step.
/// </summary>
/// <param name="Marker">The marker's value; null when the hash holds none.</param>
/// <param name="Reconciling">The value being reconciled; null when the hash holds none.</param>
/// <param name="Reset">The script replaced a missing or older marker with a new value, flagged as reconciling.</param>
/// <param name="Initialised">The script wrote the first marker, at the lowest value, flagged as reconciling.</param>
/// <param name="LastReset">
/// When the marker was last replaced or first written, by the server's clock; null when the hash holds none. A claim keeps
/// it to tell later whether the store was reset since.
/// </param>
internal readonly record struct RedisGenerationRead(long? Marker, long? Reconciling, bool Reset, bool Initialised, long? LastReset = null)
{
    /// <summary>The marker is there and its value is being reconciled.</summary>
    public bool Flagged => Marker is { } marker && Reconciling == marker;

    /// <summary>Claims and recurring occurrences wait: the marker is missing or flagged as reconciling.</summary>
    public bool Paused => Marker is null || Flagged;

    /// <summary>The read as the part answers it: {marker, reconciling, last-reset, wrote}, each '' when absent.</summary>
    /// <exception cref="InvalidOperationException">The reply is not a generation read.</exception>
    public static RedisGenerationRead From(RedisResult reply)
    {
        if (reply.Resp2Type != ResultType.Array || (RedisResult[]?)reply is not { Length: 4 } parts)
        {
            throw new InvalidOperationException($"A Redis script answered {reply} where it reads the generation marker, which is no generation read.");
        }

        var wrote = (string?)parts[3];
        return new RedisGenerationRead(Value(parts[0]), Value(parts[1]), wrote == "reset", wrote == "initialised", Value(parts[2]));
    }

    private static long? Value(RedisResult part) => (string?)part is { Length: > 0 } text ? RedisText.ParseInteger(text) : null;
}
