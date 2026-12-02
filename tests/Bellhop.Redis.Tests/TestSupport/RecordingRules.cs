namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>What the command checks need besides the recording: the store's key prefix, its layout and its scripts.</summary>
/// <param name="KeyPrefix">The prefix every key the store touches must start with.</param>
/// <param name="Layout">The key layout, for the unique keys and the concurrency counters.</param>
/// <param name="Scripts">The store's scripts by the lowercase hex SHA1 of their source.</param>
/// <param name="IsBorrowed">
/// Whether a client name is a connection of the application's multiplexer, which the store borrows; null when there
/// is none.
/// </param>
internal sealed record RecordingRules(
    string KeyPrefix, KeyLayout Layout, IReadOnlyDictionary<string, string> Scripts, Func<string, bool>? IsBorrowed = null);
