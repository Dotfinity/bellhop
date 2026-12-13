namespace Bellhop.Nodes;

/// <summary>
/// Failures in a row of a loop that retries a store call, and which of them to log as warnings: the first, then the
/// first after each further <see cref="RepeatedWarningInterval"/>, so an outage does not flood the log.
/// </summary>
/// <remarks>Not thread-safe: one loop owns it.</remarks>
internal sealed class FailureStreak(TimeProvider time)
{
    public static readonly TimeSpan RepeatedWarningInterval = TimeSpan.FromMinutes(1);

    private DateTimeOffset _lastWarning = DateTimeOffset.MinValue;

    /// <summary>The failures in a row so far; 0 after a success.</summary>
    public int Count { get; private set; }

    /// <summary>Counts a failure.</summary>
    /// <returns>Whether to log it as a warning rather than at Debug.</returns>
    public bool Failed()
    {
        Count++;
        var now = time.GetUtcNow();
        if (Count > 1 && now - _lastWarning < RepeatedWarningInterval)
        {
            return false;
        }

        _lastWarning = now;
        return true;
    }

    /// <summary>Counts a failure and logs it, as a warning or at Debug as <see cref="Failed"/> decides.</summary>
    /// <param name="exception">The failure.</param>
    /// <param name="warning">Logs it as a warning, given the failures in a row and the failure.</param>
    /// <param name="stillFailing">Logs it at Debug, given the same.</param>
    public void Log(Exception exception, Action<int, Exception> warning, Action<int, Exception> stillFailing)
    {
        if (Failed())
        {
            warning(Count, exception);
        }
        else
        {
            stillFailing(Count, exception);
        }
    }

    /// <summary>Ends the streak.</summary>
    /// <returns>The failures it had; 0 when the call was not failing.</returns>
    public int Succeeded()
    {
        var count = Count;
        Count = 0;
        return count;
    }
}
