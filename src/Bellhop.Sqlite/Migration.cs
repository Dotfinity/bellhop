using System.Globalization;

namespace Bellhop.Sqlite;

/// <summary>
/// One embedded schema migration: the SQL that brings Bellhop's tables from the version before it to <see cref="Version"/>.
/// </summary>
/// <param name="Version">The schema version the migration brings the store to.</param>
/// <param name="Description">What it changes, for the startup log and the script's comments.</param>
/// <param name="Template">The migration's SQL, with <c>{prefix}</c> where the table prefix goes.</param>
internal sealed record Migration(int Version, string Description, string Template)
{
    private const string PrefixPlaceholder = "{prefix}";

    /// <summary>
    /// The exact SQL a node runs for this migration inside one write transaction, and that the DBA script holds: the
    /// migration and the stamp of its version. Every statement is idempotent, so running it again changes nothing.
    /// </summary>
    /// <remarks>
    /// The first migration needs no check of the version before it, as it creates the table such a check reads. SQLite
    /// has no procedural block to raise an error from, so the second migration must bring its own check, for example a
    /// statement that fails on a constraint while the stored version is older than the first.
    /// </remarks>
    public string Render(string prefix)
    {
        var migration = Template.Replace(PrefixPlaceholder, prefix, StringComparison.Ordinal).TrimEnd();
        var stamp = string.Create(
            CultureInfo.InvariantCulture,
            $"UPDATE {TablePrefix.Quote(prefix, "store_state")} SET schema_version = {Version} WHERE schema_version < {Version};");
        return $"{migration}\n\n{stamp}\n";
    }
}
