namespace Bellhop.Storage;

/// <summary>What one health-check run read about the store's server.</summary>
/// <param name="Data">Values the health check's result carries, under keys the store names; never a secret.</param>
/// <param name="Degraded">Why the node should report Degraded, or null when the server gives no reason.</param>
internal sealed record StoreServerReading(IReadOnlyDictionary<string, object> Data, string? Degraded);
