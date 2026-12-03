using System.Reflection;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// A database of <see cref="HookedMultiplexer"/>: runs its hooks before each single-field HGET, each several-field HMGET
/// and each script call, then forwards them, its hooks after each script call that completed, and its rewrite of each
/// ExecuteAsync reply.
/// </summary>
#pragma warning disable CA1852 // DispatchProxy derives the proxy type from it at run time.
internal class HookedDatabase : DispatchProxy
#pragma warning restore CA1852
{
    private IDatabase _target = null!;
    private Func<RedisKey, Task>? _beforeHashGet;
    private Func<RedisKey, Task>? _beforeHashFieldsGet;
    private Func<RedisKey[], Task>? _beforeScript;
    private Func<RedisKey[], Task>? _afterScript;
    private Func<RedisKey[], RedisResult, Task>? _afterReply;
    private Func<string, IReadOnlyList<object>, RedisResult, RedisResult>? _rewrite;

    public static IDatabase Wrap(
        IDatabase target,
        Func<RedisKey, Task>? beforeHashGet,
        Func<RedisKey[], Task>? beforeScript,
        Func<RedisKey[], Task>? afterScript = null,
        Func<string, IReadOnlyList<object>, RedisResult, RedisResult>? rewrite = null,
        Func<RedisKey[], RedisResult, Task>? afterReply = null,
        Func<RedisKey, Task>? beforeHashFieldsGet = null)
    {
        var proxy = Create<IDatabase, HookedDatabase>();
        var hooked = (HookedDatabase)(object)proxy;
        hooked._target = target;
        hooked._beforeHashGet = beforeHashGet;
        hooked._beforeScript = beforeScript;
        hooked._afterScript = afterScript;
        hooked._rewrite = rewrite;
        hooked._afterReply = afterReply;
        hooked._beforeHashFieldsGet = beforeHashFieldsGet;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var method = targetMethod!;
        if (method.Name == nameof(IDatabaseAsync.HashGetAsync) && method.ReturnType == typeof(Task<RedisValue>))
        {
            return HashGetAsync(method, args!);
        }

        if (_beforeHashFieldsGet is not null && method.Name == nameof(IDatabaseAsync.HashGetAsync) && method.ReturnType == typeof(Task<RedisValue[]>))
        {
            return HashFieldsGetAsync(method, args!);
        }

        if (method.Name == nameof(IDatabaseAsync.ScriptEvaluateAsync) && method.ReturnType == typeof(Task<RedisResult>))
        {
            return ScriptEvaluateAsync(method, args!);
        }

        if (_rewrite is not null && method.Name == nameof(IDatabaseAsync.ExecuteAsync) && method.ReturnType == typeof(Task<RedisResult>))
        {
            return ExecuteAsync(method, args!);
        }

        return HookedMultiplexer.Forward(_target, method, args);
    }

    private async Task<RedisResult> ExecuteAsync(MethodInfo method, object?[] args)
    {
        var reply = await (Task<RedisResult>)HookedMultiplexer.Forward(_target, method, args)!;
        IReadOnlyList<object> arguments = args.Length > 1 && args[1] is IEnumerable<object> given ? [.. given] : [];
        return _rewrite!((string)args[0]!, arguments, reply);
    }

    private async Task<RedisValue> HashGetAsync(MethodInfo method, object?[] args)
    {
        if (_beforeHashGet is not null)
        {
            await _beforeHashGet((RedisKey)args[0]!);
        }

        return await (Task<RedisValue>)HookedMultiplexer.Forward(_target, method, args)!;
    }

    private async Task<RedisValue[]> HashFieldsGetAsync(MethodInfo method, object?[] args)
    {
        await _beforeHashFieldsGet!((RedisKey)args[0]!);
        return await (Task<RedisValue[]>)HookedMultiplexer.Forward(_target, method, args)!;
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

        if (_afterReply is not null)
        {
            await _afterReply((RedisKey[]?)args[1] ?? [], reply);
        }

        return reply;
    }
}
