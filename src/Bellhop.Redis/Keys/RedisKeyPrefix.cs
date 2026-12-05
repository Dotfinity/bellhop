namespace Bellhop.Redis.Keys;

/// <summary>The rules for the prefix every key of the Redis store starts with.</summary>
internal static class RedisKeyPrefix
{
    /// <summary>The prefix Bellhop uses unless another is configured.</summary>
    public const string Default = "bellhop:";

    public const int MaxLength = 64;

    public const string Rule =
        "it must be 1 to 64 printable ASCII characters (! to ~), with no space and neither { nor }, which would change " +
        "the hash tag that keeps the store's keys together";

    public static bool IsValid(string? prefix) =>
        !string.IsNullOrEmpty(prefix)
        && prefix.Length <= MaxLength
        && prefix.All(static c => c is >= '!' and <= '~' and not '{' and not '}');
}
