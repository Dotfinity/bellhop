using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>The argument checks every store makes, kept in one place so their messages and parameter names cannot drift.</summary>
internal static class StoreArguments
{
    /// <summary>Requires a queue name a job could be enqueued on.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="queue"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="queue"/> is not a valid queue name.</exception>
    public static void RequireQueue(string queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        if (NewJob.FindIdentifierProblem(queue, NewJob.MaxQueueLength) is { } problem)
        {
            throw new ArgumentException($"The queue is not valid. {problem}", nameof(queue));
        }
    }

    /// <summary>Requires a throttle key a job could carry.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is not a valid throttle key.</exception>
    public static void RequireThrottleKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (NewJob.FindIdentifierProblem(key, NewJob.MaxThrottleKeyLength) is { } problem)
        {
            throw new ArgumentException($"The key is not valid. {problem}", nameof(key));
        }
    }

    /// <summary>Requires an index name and value the <see cref="IJobIndex"/> contract accepts.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="index"/> or <paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException">Either breaks its length or text rules.</exception>
    public static void ValidateEntry(string index, string value)
    {
        StoreText.Validate(index, IJobIndex.MaxIndexLength, allowBlank: false, nameof(index));
        StoreText.Validate(value, IJobIndex.MaxValueLength, allowBlank: true, nameof(value));
    }

    /// <summary>Requires every key and value of the parameters to be one every store can keep; null passes.</summary>
    /// <exception cref="ArgumentNullException">A key or value is null.</exception>
    /// <exception cref="ArgumentException">A key or value breaks the parameter rules.</exception>
    public static void RequireParameters(IReadOnlyDictionary<string, string>? parameters, string paramName)
    {
        if (parameters is null)
        {
            return;
        }

        foreach (var (key, value) in parameters)
        {
            ArgumentNullException.ThrowIfNull(key, paramName);
            ArgumentNullException.ThrowIfNull(value, paramName);
            if ((JobParameters.FindKeyProblem(key) ?? JobParameters.FindValueProblem(value)) is { } problem)
            {
                throw new ArgumentException($"A parameter cannot be stored. {problem}", paramName);
            }
        }
    }

    /// <summary>The error for a lease that would end past the latest time a store can hold.</summary>
    public static ArgumentOutOfRangeException LeasePastLatestTime(string paramName, TimeSpan duration) =>
        new(paramName, duration, "The store's time plus the lease duration is not a representable time.");
}
