namespace Bellhop.Redis.Storage;

/// <summary>
/// The fields of the store-wide processing controls hash and throttles hash, as docs/redis-key-layout.md lays them out:
/// a queue's name or a throttle key is part of the field as it is.
/// </summary>
internal static class ControlFields
{
    /// <summary>"1" while the maintenance pause is on.</summary>
    public const string Maintenance = "maintenance";

    /// <summary>"1" while the queue is paused.</summary>
    public static string Paused(string queue) => "paused:" + queue;

    /// <summary>The queue's concurrency limit.</summary>
    public static string Limit(string queue) => "limit:" + queue;

    /// <summary>The concurrency key's Max.</summary>
    public static string Max(string key) => "max:" + key;

    /// <summary>The rate-limit key's rate limit: the limit, the window in microseconds and its kind, separated by colons.</summary>
    public static string Rate(string key) => "rate:" + key;
}
