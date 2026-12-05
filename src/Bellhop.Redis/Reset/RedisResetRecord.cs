using Bellhop.Redis.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Reset;

/// <summary>The namespace's reset record as Scripts/reset-record.lua read or left it, with the script's answer.</summary>
/// <param name="Answer">What the call did or found, as the script's header lists it.</param>
/// <param name="Reset">The reset the record holds, as the marker value its replacement wrote; null when there is no record.</param>
/// <param name="Acknowledged">Whether an operator acknowledged that reset.</param>
/// <param name="AcknowledgedAt">When it was acknowledged, in microseconds by the server's clock; null while unacknowledged.</param>
internal readonly record struct RedisResetRecord(string Answer, long? Reset, bool Acknowledged, long? AcknowledgedAt)
{
    /// <summary>The script's reply: {answer, state, reset, acknowledged-at}, each '' when absent.</summary>
    /// <exception cref="InvalidOperationException">The reply is not the script's.</exception>
    public static RedisResetRecord From(RedisResult reply)
    {
        if (reply.Resp2Type != ResultType.Array || (RedisResult[]?)reply is not { Length: 4 } parts || (string?)parts[0] is not { Length: > 0 } answer)
        {
            throw new InvalidOperationException($"The reset-record script answered {reply}, which is no reset record.");
        }

        return new RedisResetRecord(answer, Value(parts[2]), (string?)parts[1] == "acknowledged", Value(parts[3]));
    }

    private static long? Value(RedisResult part) => (string?)part is { Length: > 0 } text ? RedisText.ParseInteger(text) : null;
}
