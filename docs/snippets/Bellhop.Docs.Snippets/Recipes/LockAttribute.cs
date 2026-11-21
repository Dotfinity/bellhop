namespace Bellhop.Docs.Snippets.Recipes;

#region lock-attribute
/// <summary>Runs every job of this type while holding the named distributed lock.</summary>
/// <param name="name">The lock's name; while one job holds it, no other job that names it runs.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class LockAttribute(string name) : Attribute
{
    /// <summary>The lock's name.</summary>
    public string Name { get; } = name;

    /// <summary>How long an execution waits for the lock before its attempt fails; 30 seconds by default.</summary>
    public int TimeoutSeconds { get; init; } = 30;
}
#endregion
