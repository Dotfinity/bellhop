using System.Security.Cryptography;
using System.Text;

namespace Bellhop.SqlServer.Schema;

/// <summary>
/// The resource names of the SQL Server application locks (<c>sp_getapplock</c>) Bellhop takes. Application locks are
/// shared by the whole database, so each name holds the schema's name: two Bellhop schemas in one database never wait
/// for each other.
/// </summary>
/// <remarks>
/// SQL Server compares resource names in binary, whatever the database's collation, and takes at most 255 characters.
/// <see cref="BellhopSchema.GetScript"/> writes the migration's name into its script, so changing how a name is made
/// breaks the lock between nodes of different versions.
/// </remarks>
internal static class AppLockResource
{
    /// <summary>The longest resource name <c>sp_getapplock</c> takes.</summary>
    public const int MaxLength = 255;

    /// <summary>Held while migrations are applied, by a node or by a script from <see cref="BellhopSchema.GetScript"/>.</summary>
    public static string Migration(string schema) => $"bellhop:migration:{schema}";

    /// <summary>
    /// Held shared by every claim and exclusively by every change of the maintenance pause or a queue's controls, so a
    /// change waits for the claims that read the controls before it, and no claim reads them while they change.
    /// </summary>
    public static string Controls(string schema) => $"bellhop:controls:{schema}";

    /// <summary>Held by a claim from a queue with a concurrency limit, so two claims never both count the same slot free.</summary>
    public static string ConcurrencyLimits(string schema) => $"bellhop:concurrency-limits:{schema}";

    /// <summary>
    /// Held by every record of a dashboard launch in one namespace, so its id, its write and the removal of the launches
    /// past the newest the record keeps are one step against every other record of the namespace.
    /// </summary>
    public static string Launches(string schema, string namespaceName) => $"bellhop:launches:{schema}:{namespaceName}";

    /// <summary>
    /// Held by every write that creates, starts or skips occurrences of one recurring job name, so the decisions for a
    /// name are made one after another. A name too long to fit is replaced by its SHA-256 hash; two names that end up
    /// with the same resource only wait for each other.
    /// </summary>
    public static string Occurrences(string schema, string recurringJobName)
    {
        var resource = $"bellhop:occurrences:{schema}:{recurringJobName}";
        return resource.Length <= MaxLength
            ? resource
            : $"bellhop:occurrences:{schema}:sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(recurringJobName)))}";
    }
}
