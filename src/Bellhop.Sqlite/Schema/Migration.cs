using System.Globalization;

namespace Bellhop.Sqlite.Schema;

/// <summary>
/// One embedded schema migration: the SQL that brings Bellhop's tables from the version before it to <see cref="Version"/>.
/// </summary>
/// <param name="Version">The schema version the migration brings the store to.</param>
/// <param name="Description">What it changes, for the startup log and the script's comments.</param>
/// <param name="Template">The migration's SQL, with <c>{prefix}</c> where the table prefix goes.</param>
internal sealed record Migration(int Version, string Description, string Template)
{
    private const string _prefixPlaceholder = "{prefix}";

    /// <summary>
    /// The exact SQL a node runs for this migration inside one write transaction, and that the DBA script holds: the
    /// migration and the stamp of its version. Every statement is idempotent, so running it again changes nothing.
    /// </summary>
    /// <remarks>
    /// From the second migration on, the SQL first fails when the stored version is older than the version before this
    /// one, so a script started from the wrong version stops instead of stamping tables whose earlier migrations never
    /// ran. The first migration needs no such check: it creates the table the check reads.
    /// </remarks>
    public string Render(string prefix)
    {
        var migration = Template.Replace(_prefixPlaceholder, prefix, StringComparison.Ordinal).TrimEnd();
        var stamp = string.Create(
            CultureInfo.InvariantCulture,
            $"UPDATE {TablePrefix.Quote(prefix, "store_state")} SET schema_version = {Version} WHERE schema_version < {Version};");
        return Version == 1
            ? $"{migration}\n\n{stamp}\n"
            : $"{RequirePreviousVersion(prefix)}\n\n{migration}\n\n{stamp}\n";
    }

    // SQLite raises errors only from triggers, so the check is a CHECK constraint named after its message, on a temporary
    // table of the migration's connection that takes the stored version: the error reads "CHECK constraint failed: <name>".
    private string RequirePreviousVersion(string prefix)
    {
        var previous = Version - 1;
        var guard = $"temp.{TablePrefix.Quote(prefix, "migration_guard")}";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"""
            DROP TABLE IF EXISTS {guard};
            CREATE TEMP TABLE {TablePrefix.Quote(prefix, "migration_guard")} (
                stored_version INTEGER NOT NULL
                    CONSTRAINT "The Bellhop tables {prefix}_* are older than version {previous}, but migration {Version} applies only to version {previous} or later: apply the migrations before it first"
                    CHECK (stored_version >= {previous})
            );
            INSERT INTO {guard} (stored_version) SELECT schema_version FROM {TablePrefix.Quote(prefix, "store_state")};
            DROP TABLE {guard};
            """);
    }
}
