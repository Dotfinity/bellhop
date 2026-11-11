namespace Bellhop.Attributes;

/// <summary>Sets what happens when a job of this type is created with a unique key that an active job holds.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class UniqueAttribute : Attribute
{
    /// <summary>Gets or sets the duplicate policy.</summary>
    public DuplicatePolicy Policy { get; set; } = DuplicatePolicy.Ignore;
}
