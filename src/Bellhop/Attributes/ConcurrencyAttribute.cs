namespace Bellhop.Attributes;

/// <summary>
/// Sets the concurrency key that limits how many jobs with it run at once across all nodes: one at a time, unless a Max
/// is set for the key through <see cref="Throttling.IThrottleManager"/>.
/// </summary>
/// <param name="key">
/// The concurrency key. A <c>{Name}</c> placeholder, as in <c>tenant:{TenantId}</c>, is filled at enqueue from the
/// job's top-level property of that name, so each tenant's jobs share a key of their own.
/// </param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class ConcurrencyAttribute(string key) : Attribute
{
    /// <summary>Gets the concurrency key, or the template it is filled from.</summary>
    public string Key { get; } = key;
}
