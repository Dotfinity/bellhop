using System.Reflection;
using Bellhop.Storage;

namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// A store as a node sees one without notifications, for the schedule-to-start measure without them: Bellhop has no
/// option that turns PostgreSQL's LISTEN off and its store type is internal, so this forwards every call to the real
/// store but two. Its wait for work never ends, as a store without notifications behaves, and its capabilities lack
/// PushNotifications.
/// </summary>
// Not sealed: DispatchProxy derives the proxy type from this one.
public class NotificationlessStore : DispatchProxy
{
    private static readonly Task _neverEnds = new TaskCompletionSource().Task;

    private IJobStore? _inner;

    public static IJobStore Wrap(IJobStore inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        var proxy = Create<IJobStore, NotificationlessStore>();
        ((NotificationlessStore)(object)proxy)._inner = inner;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        var inner = _inner ?? throw new InvalidOperationException("The store is not wrapped yet.");
        if (targetMethod.Name == nameof(IJobStore.WaitForWorkAsync))
        {
            return _neverEnds.WaitAsync((CancellationToken)args![0]!);
        }

        // The store's own exceptions reach the caller unwrapped, as they would without the proxy.
        var result = targetMethod.Invoke(inner, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
        return targetMethod.Name == nameof(IJobStore.GetCapabilitiesAsync)
            ? WithoutPushNotificationsAsync((Task<StoreCapabilities>)result!)
            : result;
    }

    private static async Task<StoreCapabilities> WithoutPushNotificationsAsync(Task<StoreCapabilities> capabilities) =>
        await capabilities & ~StoreCapabilities.PushNotifications;
}
