namespace Bellhop.Notifications;

/// <summary>
/// The wait after a delivery's attempt before the next one: 10 s after the first, 2 min after the second, 8 min after
/// the third and 10 min after every later one, so the default five attempts span 20 min 10 s. No jitter: one node, the
/// notification lease holder, sends every delivery.
/// </summary>
internal static class NotificationBackoff
{
    private static readonly TimeSpan First = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Second = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Third = TimeSpan.FromMinutes(8);
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(10);

    /// <summary>The wait after attempt <paramref name="attempt"/>, counted from 1.</summary>
    public static TimeSpan After(int attempt) => attempt switch
    {
        <= 1 => First,
        2 => Second,
        3 => Third,
        _ => Longest,
    };
}
