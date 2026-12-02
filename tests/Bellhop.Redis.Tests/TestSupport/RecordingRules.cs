namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>What the command checks need besides the recording: the store's key prefix, its layout and its scripts.</summary>
/// <param name="KeyPrefix">The prefix every key the store touches must start with.</param>
/// <param name="Layout">The key layout, for the unique keys and the concurrency counters.</param>
/// <param name="Scripts">The store's scripts by the lowercase hex SHA1 of their source.</param>
/// <param name="IsBorrowed">
/// Whether a client name is a connection of the application's multiplexer, which the store borrows; null when there
/// is none.
/// </param>
/// <param name="SpanningScripts">
/// The SHA1s of the scripts declared to span store-wide keys, whose KEYS may hold one namespace's keys and store-wide
/// ones; none when null.
/// </param>
/// <param name="TimeOffsets">
/// Every offset, in microseconds, the test's stores added to the server's clock: ARGV[1] is a TIME reply plus one of them.
/// Only zero when null.
/// </param>
internal sealed record RecordingRules(
    string KeyPrefix,
    KeyLayout Layout,
    IReadOnlyDictionary<string, string> Scripts,
    Func<string, bool>? IsBorrowed = null,
    IReadOnlySet<string>? SpanningScripts = null,
    IReadOnlyCollection<long>? TimeOffsets = null);
