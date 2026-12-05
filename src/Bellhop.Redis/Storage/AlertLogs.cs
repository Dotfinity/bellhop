using System.Globalization;

namespace Bellhop.Redis.Storage;

/// <summary>
/// The store-wide logs of the events alert rules watch, by the name their keys end with: each kind its own log, failed
/// attempts one per attempt number, so a rule watching one attempt number reads only its events.
/// </summary>
internal static class AlertLogs
{
    /// <summary>Every transition into DeadLettered.</summary>
    public const string DeadLetters = "dead-letters";

    /// <summary>Every record of missed instants.</summary>
    public const string Misses = "misses";

    /// <summary>Every occurrence's start, with its lateness.</summary>
    public const string Starts = "starts";

    /// <summary>The marks of the lost nodes delivered, which have no log.</summary>
    public const string Nodes = "nodes";

    /// <summary>Every failed attempt whose attempt number is the one given.</summary>
    public static string Failures(int attempt) => "failures:" + attempt.ToString(CultureInfo.InvariantCulture);
}
