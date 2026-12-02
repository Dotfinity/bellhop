using System.Reflection;
using System.Runtime.ExceptionServices;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// The application's multiplexer, as a store borrows it, with hooks the test runs before every single-field HGET (the
/// read of the layout version a migration makes after it took the lock and before it records the version, the one point
/// where a test can change what the store finds next) and before every script call. Everything else goes to the real
/// multiplexer.
/// </summary>
/// <remarks>A <see cref="DispatchProxy"/>, which forwards each call through reflection; for tests only.</remarks>
#pragma warning disable CA1852 // DispatchProxy derives the proxy type from it at run time.
internal class HookedMultiplexer : DispatchProxy
#pragma warning restore CA1852
{
    private IConnectionMultiplexer _target = null!;
    private Func<RedisKey, Task>? _beforeHashGet;
    private Func<RedisKey[], Task>? _beforeScript;

    /// <summary>
    /// Wraps <paramref name="target"/>: <paramref name="beforeHashGet"/> gets the hash's key, <paramref name="beforeScript"/>
    /// the script call's KEYS; a hook that throws fails the call without sending it.
    /// </summary>
    public static IConnectionMultiplexer Wrap(
        IConnectionMultiplexer target, Func<RedisKey, Task>? beforeHashGet = null, Func<RedisKey[], Task>? beforeScript = null)
    {
        var proxy = Create<IConnectionMultiplexer, HookedMultiplexer>();
        var hooked = (HookedMultiplexer)(object)proxy;
        hooked._target = target;
        hooked._beforeHashGet = beforeHashGet;
        hooked._beforeScript = beforeScript;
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
        return targetMethod!.Name == nameof(IConnectionMultiplexer.GetDatabase)
            ? HookedDatabase.Wrap((IDatabase)result!, _beforeHashGet, _beforeScript)
            : result;
    }
}
