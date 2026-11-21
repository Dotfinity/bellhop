using System.Globalization;
using Bellhop.Logging;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Throttling;

internal sealed class ThrottleManager(NodeStore node, ILogger<ThrottleManager> logger) : IThrottleManager
{
    public async Task<bool> SetConcurrencyKeyMaxAsync(string key, int? max, CancellationToken ct = default)
    {
        RequireKey(key);
        if (max is { } value && value < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(max), value, "A concurrency key's Max must be at least 1. Pass null to remove it, so the key is a mutex again.");
        }

        var described = max?.ToString(CultureInfo.InvariantCulture) ?? "1 (none set)";
        var changed = await CallStoreAsync(
            store => store.SetConcurrencyKeyMaxAsync(key, max, ct), $"set the Max of concurrency key \"{key}\" to {described}", ct).ConfigureAwait(false);
        if (changed)
        {
            BellhopLog.ConcurrencyKeyMaxSet(logger, key, described);
        }
        else
        {
            var setting = $"the concurrency Max {described}";
            BellhopLog.ThrottleUnchanged(logger, key, setting);
        }

        return changed;
    }

    public async Task<bool> SetRateLimitAsync(string key, RateLimit? limit, CancellationToken ct = default)
    {
        RequireKey(key);
        var described = Describe(limit);
        var changed = await CallStoreAsync(
            store => store.SetRateLimitAsync(key, limit, ct), $"set the rate limit of rate-limit key \"{key}\" to {described}", ct).ConfigureAwait(false);
        if (changed)
        {
            BellhopLog.RateLimitSet(logger, key, described);
        }
        else
        {
            var setting = $"the rate limit {described}";
            BellhopLog.ThrottleUnchanged(logger, key, setting);
        }

        return changed;
    }

    public Task<IReadOnlyList<ThrottleSettings>> GetThrottlesAsync(CancellationToken ct = default) =>
        CallStoreAsync(
            async store => await store.GetThrottlesAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned nothing from GetThrottlesAsync; it must return the settings."),
            "read the throttle settings",
            ct);

    private static string Describe(RateLimit? limit) =>
        limit is null
            ? "none"
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{limit.Limit} {(limit.Limit == 1 ? "start" : "starts")} per {limit.Window:c} ({(limit.Kind == RateLimitWindow.Sliding ? "sliding" : "fixed")} windows)");

    private async Task<T> CallStoreAsync<T>(Func<IJobStore, Task<T>> call, string action, CancellationToken ct)
    {
        var store = node.Get();
        try
        {
            return await call(store).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            BellhopLog.ThrottleChangeFailed(logger, action, exception);
            throw;
        }
    }

    // The value is never quoted: it may hold control characters.
    private static void RequireKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (NewJob.FindIdentifierProblem(key, NewJob.MaxThrottleKeyLength) is { } problem)
        {
            throw new ArgumentException(
                $"The key is not a valid throttle key. {problem} A throttle key is 1 to {NewJob.MaxThrottleKeyLength} characters, " +
                "with no control character and no white space at either end.",
                nameof(key));
        }
    }
}
