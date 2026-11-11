namespace Bellhop.Attributes;

/// <summary>
/// Gives a job type a stable name, its identity in storage. Without it the type's simple name is used, so
/// renaming the type would orphan its stored jobs.
/// </summary>
/// <param name="name">The stable name stored with each job of this type.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class JobNameAttribute(string name) : Attribute
{
    /// <summary>Gets the stable name stored with each job of this type.</summary>
    public string Name { get; } = name;

    /// <summary>Gets or sets earlier names of this job. Stored jobs with one of them are read as this job.</summary>
    public string[] Aliases { get; set; } = [];

    /// <summary>Gets or sets a human-readable name for display. It is not part of the job's identity.</summary>
    public string? Display { get; set; }
}
