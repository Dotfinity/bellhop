namespace Bellhop.Attributes;

/// <summary>Sets the concurrency key that limits how many jobs of this type run at once across all nodes.</summary>
/// <param name="key">The concurrency key.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class ConcurrencyAttribute(string key) : Attribute
{
    /// <summary>Gets the concurrency key.</summary>
    public string Key { get; } = key;
}
