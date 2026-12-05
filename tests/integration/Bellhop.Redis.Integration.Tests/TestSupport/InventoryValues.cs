using System.Globalization;
using Bellhop.Nodes;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>The names and records <see cref="RedisInventory"/> seeds, which its cases filter by.</summary>
internal static class InventoryValues
{
    /// <summary>The small queue of the rare template <paramref name="k"/>; queue-007 holds the jobs of task-7.</summary>
    public static string SmallQueue(int k) => string.Create(CultureInfo.InvariantCulture, $"queue-{k:D3}");

    /// <summary>The tag of the rare template <paramref name="k"/>.</summary>
    public static string RareTag(int k) => string.Create(CultureInfo.InvariantCulture, $"customer:{k}");

    public static string ConcurrencyKey(int i) => string.Create(CultureInfo.InvariantCulture, $"key-{i:D3}");

    public static string NodeName(int n) => string.Create(CultureInfo.InvariantCulture, $"node-{n:D2}");

    public static NodeSample Sample(string node, DateTimeOffset takenAt) => new()
    {
        Node = node,
        TakenAt = takenAt,
        Cpu = 0.25,
        WorkingSet = 210_000_000,
        GcHeap = 64_000_000,
        ThreadPoolQueue = 2,
        InFlight = 3,
        Concurrency = 8,
        WorkerUtilisation = 0.375,
    };
}
