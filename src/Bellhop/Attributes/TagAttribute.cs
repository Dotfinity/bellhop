namespace Bellhop.Attributes;

/// <summary>
/// Tags every job of this type when it is created through <see cref="Jobs.IJobClient"/> or as a recurring occurrence,
/// so the jobs can be found by the tag. Give it once per tag.
/// </summary>
/// <remarks>
/// The tags join those of <see cref="EnqueueOptions.Tags"/> and of enqueue middleware; a tag given twice is kept once.
/// A tag that is not valid fails the job type's registration, and so the host's start.
/// </remarks>
/// <param name="tag">
/// The tag: <c>key</c> or <c>key:value</c>, such as <c>billing</c> or <c>team:payments</c>, as
/// <see cref="EnqueueOptions.Tags"/> describes it.
/// </param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
public sealed class TagAttribute(string tag) : Attribute
{
    /// <summary>Gets the tag.</summary>
    public string Tag { get; } = tag;
}
