using System.Text;

namespace Bellhop.PostgreSql.Schema;

/// <summary>
/// The keys of the PostgreSQL advisory locks Bellhop takes. Advisory locks are shared by the whole database, so each key
/// is derived from the schema's name: two Bellhop schemas in one database never wait for each other.
/// </summary>
/// <remarks>
/// A key is the 64-bit FNV-1a hash of a fixed text, computed here rather than with a server function so that it never
/// changes with the PostgreSQL version and <see cref="BellhopSchema.GetScript"/> can write it into its script. Changing
/// how a key is made breaks the lock between nodes of different versions.
/// </remarks>
internal static class AdvisoryLockKey
{
    private const ulong _offsetBasis = 14695981039346656037;
    private const ulong _prime = 1099511628211;

    /// <summary>Held while migrations are applied, by a node or by a script from <see cref="BellhopSchema.GetScript"/>.</summary>
    public static long Migration(string schema) => Hash($"bellhop:migration:{schema}");

    /// <summary>
    /// Held shared by every claim and exclusively by every change of the maintenance pause or a queue's controls, so a
    /// change waits for the claims that read the controls before it, and no claim reads them while they change.
    /// </summary>
    public static long Controls(string schema) => Hash($"bellhop:controls:{schema}");

    /// <summary>Held by a claim from a queue with a concurrency limit, so two claims never both count the same slot free.</summary>
    public static long ConcurrencyLimits(string schema) => Hash($"bellhop:concurrency-limits:{schema}");

    /// <summary>
    /// Held by every write that creates, starts or skips occurrences of one recurring job name, so the decisions for a
    /// name are made one after another. Two names whose keys collide only wait for each other.
    /// </summary>
    public static long Occurrences(string schema, string recurringJobName) => Hash($"bellhop:occurrences:{schema}:{recurringJobName}");

    /// <summary>
    /// Held by every record of a dashboard launch in one namespace, so its id, its write and the removal of the launches
    /// past the newest the record keeps are one step against every other record of the namespace.
    /// </summary>
    public static long Launches(string schema, string namespaceName) => Hash($"bellhop:launches:{schema}:{namespaceName}");

    private static long Hash(string text)
    {
        var hash = _offsetBasis;
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            hash = (hash ^ b) * _prime;
        }

        return unchecked((long)hash);
    }
}
