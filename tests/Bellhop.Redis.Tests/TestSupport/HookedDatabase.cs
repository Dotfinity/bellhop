using System.Reflection;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>A database of <see cref="HookedMultiplexer"/>: runs the hook before each single-field HGET, then forwards it.</summary>
#pragma warning disable CA1852 // DispatchProxy derives the proxy type from it at run time.
internal class HookedDatabase : DispatchProxy
#pragma warning restore CA1852
{
    private IDatabase _target = null!;
    private Func<RedisKey, Task> _beforeHashGet = null!;

    public static IDatabase Wrap(IDatabase target, Func<RedisKey, Task> beforeHashGet)
    {
        var proxy = Create<IDatabase, HookedDatabase>();
        var hooked = (HookedDatabase)(object)proxy;
        hooked._target = target;
        hooked._beforeHashGet = beforeHashGet;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var method = targetMethod!;
        if (method.Name == nameof(IDatabaseAsync.HashGetAsync) && method.ReturnType == typeof(Task<RedisValue>))
        {
            return HashGetAsync(method, args!);
        }

        return HookedMultiplexer.Forward(_target, method, args);
    }

    private async Task<RedisValue> HashGetAsync(MethodInfo method, object?[] args)
    {
        await _beforeHashGet((RedisKey)args[0]!);
        return await (Task<RedisValue>)HookedMultiplexer.Forward(_target, method, args)!;
    }
}
