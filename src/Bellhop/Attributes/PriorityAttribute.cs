namespace Bellhop.Attributes;

/// <summary>Sets the priority of jobs of this type within their queue.</summary>
/// <param name="priority">The priority.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class PriorityAttribute(int priority) : Attribute
{
    /// <summary>Gets the priority.</summary>
    public int Priority { get; } = priority;
}
