namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// One read of the dashboard, through its JSON API, or one retention cleanup, run against <see cref="RedisInventory"/>.
/// </summary>
/// <param name="Name">The case's name, its theory row.</param>
/// <param name="Run">The read or cleanup; it checks its own answer.</param>
/// <param name="MaxEntries">
/// The most entries its range reads may ask for and hash reads it may send together, about what it uses: a read past its
/// page goes over.
/// </param>
/// <param name="Grows">Why its work follows its data, when it may grow with the store; null for a read bounded by its page.</param>
/// <param name="Skip">Why the case is not run, for a read the store cannot bound yet.</param>
internal sealed record InventoryCase(string Name, Func<RedisInventory, Task> Run, long MaxEntries, string? Grows = null, string? Skip = null);
