using System.Reflection;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// A server of <see cref="HookedMultiplexer"/>: forwards every call, and gives each ExecuteAsync reply to its rewrite, as
/// a server of another name would answer.
/// </summary>
#pragma warning disable CA1852 // DispatchProxy derives the proxy type from it at run time.
internal class HookedServer : DispatchProxy
#pragma warning restore CA1852
{
    private IServer _target = null!;
    private Func<string, IReadOnlyList<object>, RedisResult, RedisResult> _rewrite = null!;

    public static IServer Wrap(IServer target, Func<string, IReadOnlyList<object>, RedisResult, RedisResult> rewrite)
    {
        var proxy = Create<IServer, HookedServer>();
        var hooked = (HookedServer)(object)proxy;
        hooked._target = target;
        hooked._rewrite = rewrite;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var method = targetMethod!;
        return method.Name == nameof(IServer.ExecuteAsync) && method.ReturnType == typeof(Task<RedisResult>)
            ? ExecuteAsync(method, args!)
            : HookedMultiplexer.Forward(_target, method, args);
    }

    // ExecuteAsync(command, args...) or ExecuteAsync(database, command, args, flags): the command is the first string.
    private async Task<RedisResult> ExecuteAsync(MethodInfo method, object?[] args)
    {
        var reply = await (Task<RedisResult>)HookedMultiplexer.Forward(_target, method, args)!;
        var at = args[0] is string ? 0 : 1;
        IReadOnlyList<object> arguments = args.Length > at + 1 && args[at + 1] is IEnumerable<object> given ? [.. given] : [];
        return _rewrite((string)args[at]!, arguments, reply);
    }
}
