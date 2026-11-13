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
/// measurement that is back within the threshold is logged once. The store reads its clock somewhere within the call,
/// so a measurement is only as exact as half the call's round trip; one that cannot tell which side of the threshold the
/// skew is on is left out, so a slow store is never taken for a skewed clock. Measurements may come from several loops
/// at once.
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
    /// positive when the node's clock is ahead. The middle is the best estimate: the store may have read its clock
    /// anywhere within the call.
    /// </summary>
    public static TimeSpan Measure(DateTimeOffset nodeBefore, DateTimeOffset storeNow, DateTimeOffset nodeAfter) =>
        nodeBefore + ((nodeAfter - nodeBefore) / 2) - storeNow;

    /// <summary>Reads the store's clock and records the skew; a failed read is logged and measured again next time.</summary>
    public async Task CheckAsync(IJobStore store, CancellationToken ct)
    {
        var before = _time.GetUtcNow();
        DateTimeOffset storeNow;
        try
        {
            storeNow = await store.GetUtcNowAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            BellhopLog.ClockSkewCheckFailed(_logger, exception);
            return;
        }

        Record(before, storeNow, _time.GetUtcNow());
    }

    /// <summary>
    /// Records the store's time read by a call that began at <paramref name="nodeBefore"/> and ended at
    /// <paramref name="nodeAfter"/> on this node's clock.
    /// </summary>
    public void Record(DateTimeOffset nodeBefore, DateTimeOffset storeNow, DateTimeOffset nodeAfter) =>
        Record(Measure(nodeBefore, storeNow, nodeAfter), (nodeAfter - nodeBefore).Duration() / 2);

    /// <summary>Records a measured skew, and logs it when it is above the threshold or has just come back within it.</summary>
    /// <param name="skew">The measured skew.</param>
    /// <param name="uncertainty">
    /// How far the true skew may be from <paramref name="skew"/>, ahead or behind. A measurement that may be on either
    /// side of the threshold changes nothing.
    /// </param>
    public void Record(TimeSpan skew, TimeSpan uncertainty = default)
    {
        var threshold = _options.Value.ClockSkewThreshold;
        var size = skew.Duration();
        var direction = skew < TimeSpan.Zero ? "behind" : "ahead of";
        if (size - uncertainty <= threshold && size + uncertainty > threshold)
        {
            return;
        }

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
