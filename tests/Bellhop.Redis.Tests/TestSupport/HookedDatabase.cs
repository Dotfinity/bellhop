using System.Reflection;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// A database of <see cref="HookedMultiplexer"/>: runs its hooks before each single-field HGET and each script call, then
/// forwards them, and its hook after each script call that completed.
/// </summary>
#pragma warning disable CA1852 // DispatchProxy derives the proxy type from it at run time.
internal class HookedDatabase : DispatchProxy
#pragma warning restore CA1852
{
    private IDatabase _target = null!;
    private Func<RedisKey, Task>? _beforeHashGet;
    private Func<RedisKey[], Task>? _beforeScript;
    private Func<RedisKey[], Task>? _afterScript;

    public static IDatabase Wrap(
        IDatabase target, Func<RedisKey, Task>? beforeHashGet, Func<RedisKey[], Task>? beforeScript, Func<RedisKey[], Task>? afterScript = null)
    {
        var proxy = Create<IDatabase, HookedDatabase>();
        var hooked = (HookedDatabase)(object)proxy;
        hooked._target = target;
        hooked._beforeHashGet = beforeHashGet;
        hooked._beforeScript = beforeScript;
        hooked._afterScript = afterScript;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var method = targetMethod!;
        if (method.Name == nameof(IDatabaseAsync.HashGetAsync) && method.ReturnType == typeof(Task<RedisValue>))
        {
            return HashGetAsync(method, args!);
        }

        if (method.Name == nameof(IDatabaseAsync.ScriptEvaluateAsync) && method.ReturnType == typeof(Task<RedisResult>))
        {
            return ScriptEvaluateAsync(method, args!);
        }

        return HookedMultiplexer.Forward(_target, method, args);
    }

    private async Task<RedisValue> HashGetAsync(MethodInfo method, object?[] args)
    {
        if (_beforeHashGet is not null)
        {
            await _beforeHashGet((RedisKey)args[0]!);
        }

        return await (Task<RedisValue>)HookedMultiplexer.Forward(_target, method, args)!;
    }

    private async Task<RedisResult> ScriptEvaluateAsync(MethodInfo method, object?[] args)
    {
        if (_beforeScript is not null)
        {
            await _beforeScript((RedisKey[]?)args[1] ?? []);
        }

        var reply = await (Task<RedisResult>)HookedMultiplexer.Forward(_target, method, args)!;
        if (_afterScript is not null)
        {
            await _afterScript((RedisKey[]?)args[1] ?? []);
        }

        return reply;
    }
}
