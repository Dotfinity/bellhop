using System.Reflection;
using Bellhop.Storage;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

/// <summary>
/// A store with push notifications, for proving <see cref="Harness.NotificationlessStore"/> takes them away: the
/// in-memory store has none. Its wait for work ends at once and its capabilities add PushNotifications; every other
/// call goes to the in-memory store it wraps.
/// </summary>
// Not sealed: DispatchProxy derives the proxy type from this one.
public class PushingStore : DispatchProxy
{
    private IJobStore? _inner;

    public static IJobStore Over(IJobStore inner)
    {
        var proxy = Create<IJobStore, PushingStore>();
        ((PushingStore)(object)proxy)._inner = inner;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        var inner = _inner!;
        return targetMethod.Name switch
        {
            nameof(IJobStore.WaitForWorkAsync) => Task.CompletedTask,
            nameof(IJobStore.GetCapabilitiesAsync) => WithPushNotificationsAsync(inner, (CancellationToken)args![0]!),
            _ => targetMethod.Invoke(inner, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null),
        };
    }

    private static async Task<StoreCapabilities> WithPushNotificationsAsync(IJobStore inner, CancellationToken ct) =>
        await inner.GetCapabilitiesAsync(ct) | StoreCapabilities.PushNotifications;
}
