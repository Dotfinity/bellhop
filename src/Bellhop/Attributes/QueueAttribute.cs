namespace Bellhop.Attributes;

// This and the other job metadata attributes hold values only; the registry validates them when the job type is
// registered, so reading one never throws.

/// <summary>Sets the queue jobs of this type are enqueued in.</summary>
/// <param name="name">The queue name.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class QueueAttribute(string name) : Attribute
{
    /// <summary>Gets the queue name.</summary>
    public string Name { get; } = name;
}
