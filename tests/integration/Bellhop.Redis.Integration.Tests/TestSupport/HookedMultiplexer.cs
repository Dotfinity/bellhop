using System.Reflection;
using System.Runtime.ExceptionServices;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// The application's multiplexer, as a store borrows it, with hooks the test runs before every single-field HGET (the
/// read of the layout version a migration makes after it took the lock and before it records the version, the one point
/// where a test can change what the store finds next), before every several-field HMGET (as a read that pages a set
/// makes of each entry's job), before every script call and after every script call that
/// completed; a rewrite of the replies of commands sent with ExecuteAsync, as a server of another name would answer;
/// and, when asked, a <see cref="DeafSubscriber"/> for its subscriber. Everything else goes to the real multiplexer.
/// </summary>
/// <remarks>A <see cref="DispatchProxy"/>, which forwards each call through reflection; for tests only.</remarks>
#pragma warning disable CA1852 // DispatchProxy derives the proxy type from it at run time.
internal class HookedMultiplexer : DispatchProxy
#pragma warning restore CA1852
{
    private IConnectionMultiplexer _target = null!;
    private Func<RedisKey, Task>? _beforeHashGet;
    private Func<RedisKey, Task>? _beforeHashFieldsGet;
    private Func<RedisKey[], Task>? _beforeScript;
    private Func<RedisKey[], Task>? _afterScript;
    private Func<RedisKey[], RedisResult, Task>? _afterReply;
    private Func<string, IReadOnlyList<object>, RedisResult, RedisResult>? _rewrite;
    private bool _deaf;

    /// <summary>
    /// Wraps <paramref name="target"/>: <paramref name="beforeHashGet"/> gets the hash's key, <paramref name="beforeScript"/>
    /// and <paramref name="afterScript"/> the script call's KEYS; a hook before that throws fails the call without
    /// sending it, a hook after that throws fails the call whose script ran, as a reply lost on the way does. With
    /// <paramref name="deaf"/>, no message published to what it subscribes to reaches the subscriber's handlers.
    /// <paramref name="rewrite"/> gets the command, its arguments and the reply of every ExecuteAsync that completed, on a
    /// database or a server, and gives the reply the caller sees. <paramref name="afterReply"/> gets the KEYS and the reply
    /// of every script call that completed, after <paramref name="afterScript"/>, and holds the reply back while it runs.
    /// <paramref name="beforeHashFieldsGet"/> gets the hash's key of every HMGET of several fields, before it is sent.
    /// </summary>
    public static IConnectionMultiplexer Wrap(
        IConnectionMultiplexer target,
        Func<RedisKey, Task>? beforeHashGet = null,
        Func<RedisKey[], Task>? beforeScript = null,
        Func<RedisKey[], Task>? afterScript = null,
        bool deaf = false,
        Func<string, IReadOnlyList<object>, RedisResult, RedisResult>? rewrite = null,
        Func<RedisKey[], RedisResult, Task>? afterReply = null,
        Func<RedisKey, Task>? beforeHashFieldsGet = null)
    {
        var proxy = Create<IConnectionMultiplexer, HookedMultiplexer>();
        var hooked = (HookedMultiplexer)(object)proxy;
        hooked._target = target;
        hooked._beforeHashGet = beforeHashGet;
        hooked._beforeScript = beforeScript;
        hooked._afterScript = afterScript;
        hooked._deaf = deaf;
        hooked._rewrite = rewrite;
        hooked._afterReply = afterReply;
        hooked._beforeHashFieldsGet = beforeHashFieldsGet;
        return proxy;
    }

    /// <summary>Calls the method on the target, throwing what it throws.</summary>
    internal static object? Forward(object target, MethodInfo method, object?[]? arguments)
    {
        try
        {
            return method.Invoke(target, arguments);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var result = Forward(_target, targetMethod!, args);
        return targetMethod!.Name switch
        {
            nameof(IConnectionMultiplexer.GetDatabase) => HookedDatabase.Wrap((IDatabase)result!, _beforeHashGet, _beforeScript, _afterScript, _rewrite, _afterReply, _beforeHashFieldsGet),
            nameof(IConnectionMultiplexer.GetSubscriber) when _deaf => DeafSubscriber.Wrap((ISubscriber)result!),
            nameof(IConnectionMultiplexer.GetServer) when _rewrite is not null => HookedServer.Wrap((IServer)result!, _rewrite),
            nameof(IConnectionMultiplexer.GetServers) when _rewrite is not null => ((IServer[])result!).Select(s => HookedServer.Wrap(s, _rewrite)).ToArray(),
            _ => result,
        };
    }
}
