using Bellhop.Redis.Keys;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>A namespace's tags in use as the store keeps them: the <c>tags</c> sorted set, read on the admin connection.</summary>
internal static class TagRegistry
{
    /// <summary>Checks the namespace's tags are exactly <paramref name="expected"/>, each with its score, lowest score first.</summary>
    public static async Task ShouldHoldAsync(IDatabase admin, RedisKeys keys, params (string Tag, long Score)[] expected)
    {
        var held = await admin.SortedSetRangeByRankWithScoresAsync(keys.Tags);
        held.Select(e => ((string)e.Element!, (long)e.Score)).Should().Equal(expected, "the namespace's tags in use are these, by the number each came into use with");
    }
}
