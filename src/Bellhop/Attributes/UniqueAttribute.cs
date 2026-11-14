namespace Bellhop.Attributes;

/// <summary>Sets what happens when a job of this type is created with a unique key that an active job holds.</summary>
/// <remarks>
/// The key itself depends on the job's data, so each call gives it in <see cref="EnqueueOptions.UniqueKey"/>; a call
/// without one creates its job as usual. A policy set fluently in AddBellhop wins over this one, and one set on the call
/// wins over both.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class UniqueAttribute : Attribute
{
    /// <summary>Gets or sets the duplicate policy.</summary>
    public DuplicatePolicy Policy { get; set; } = DuplicatePolicy.Ignore;
}
