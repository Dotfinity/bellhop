using Bellhop.Logging;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Nodes;

/// <summary>
/// Compares this node's clock with the store's and warns when they differ by more than ClockSkewThreshold, ahead or
/// behind. It only reports: every decision that needs a time is the store's.
/// </summary>
/// <remarks>
/// A lasting skew is a warning when it is first measured and then once a minute, at Debug in between, and the
/// measurement that is back within the threshold is logged once. Measurements may come from several loops at once.
/// </remarks>
internal sealed class ClockSkewMonitor
{
    private readonly Lock _lock = new();
    private readonly IOptions<BellhopOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<ClockSkewMonitor> _logger;
    private readonly FailureStreak _skewed;

    public ClockSkewMonitor(IOptions<BellhopOptions> options, TimeProvider time, ILogger<ClockSkewMonitor> logger)
    {
        _options = options;
        _time = time;
        _logger = logger;
        _skewed = new FailureStreak(time);
    }

    /// <summary>
    /// The difference between the node's clock at the middle of a store call and the store's time read by that call:
    /// positive when the node's clock is ahead. Taking the middle keeps the call's round trip out of the skew.
    /// </summary>
    public static TimeSpan Measure(DateTimeOffset nodeBefore, DateTimeOffset storeNow, DateTimeOffset nodeAfter) =>
        nodeBefore + ((nodeAfter - nodeBefore) / 2) - storeNow;

    /// <summary>Reads the store's clock and records the skew; a failed read is logged and measured again next time.</summary>
    public async Task CheckAsync(IJobStore store, CancellationToken ct)
    {
        TimeSpan skew;
        try
        {
            var before = _time.GetUtcNow();
            var storeNow = await store.GetUtcNowAsync(ct).ConfigureAwait(false);
            skew = Measure(before, storeNow, _time.GetUtcNow());
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            BellhopLog.ClockSkewCheckFailed(_logger, exception);
            return;
        }

        Record(skew);
    }

    /// <summary>Records a measured skew, and logs it when it is above the threshold or has just come back within it.</summary>
    public void Record(TimeSpan skew)
    {
        var threshold = _options.Value.ClockSkewThreshold;
        var size = skew.Duration();
        var direction = skew < TimeSpan.Zero ? "behind" : "ahead of";
        if (size <= threshold)
        {
            int ended;
            lock (_lock)
            {
                ended = _skewed.Succeeded();
            }

            if (ended > 0)
            {
                BellhopLog.ClockSkewCleared(_logger, size, direction, threshold);
            }

            return;
        }

        bool warn;
        lock (_lock)
        {
            warn = _skewed.Failed();
        }

        if (warn)
        {
            BellhopLog.ClockSkewDetected(_logger, size, direction, threshold);
        }
        else
        {
            BellhopLog.ClockSkewStillDetected(_logger, size, direction, threshold);
        }
    }
}
