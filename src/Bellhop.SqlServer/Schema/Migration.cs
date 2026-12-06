using System.Globalization;

namespace Bellhop.SqlServer.Schema;

/// <summary>
/// One embedded schema migration: the SQL that brings a schema from the version before it to <see cref="Version"/>.
/// </summary>
/// <param name="Version">The schema version the migration brings the store to.</param>
/// <param name="Description">What it changes, for the startup log and the script's comments.</param>
/// <param name="Template">The migration's SQL, one T-SQL batch, with <c>{schema}</c> where the quoted schema name goes.</param>
internal sealed record Migration(int Version, string Description, string Template)
{
    private const string _schemaPlaceholder = "{schema}";

    /// <summary>
    /// The exact SQL a node runs for this migration inside one transaction, and that the DBA script holds: the
    /// migration and the stamp of its version, as one batch. Every statement is idempotent, so running it again changes
    /// nothing.
    /// </summary>
    /// <remarks>
    /// From the second migration on, the SQL first fails when the stored version is older than the version before
    /// this one, so a script started from the wrong version stops instead of stamping a schema whose earlier
    /// migrations never ran. The first migration needs no such check: it creates the table the check reads.
    /// </remarks>
    public string Render(string schema)
    {
        var quoted = SchemaName.Quote(schema);
        var migration = Template.Replace(_schemaPlaceholder, quoted, StringComparison.Ordinal).TrimEnd();
        var stamp = string.Create(
            CultureInfo.InvariantCulture,
            $"UPDATE {quoted}.store_state SET schema_version = {Version} WHERE schema_version < {Version};");
        return Version == 1
            ? $"{migration}\n\n{stamp}\n"
            : $"{RequirePreviousVersion(schema, quoted)}\n\n{migration}\n\n{stamp}\n";
    }

    private string RequirePreviousVersion(string schema, string quoted)
    {
        var previous = Version - 1;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"""
            DECLARE @stored_version int = (SELECT schema_version FROM {quoted}.store_state);
            IF @stored_version < {previous}
            BEGIN
                DECLARE @guard_message nvarchar(2048) = CONCAT(N'The Bellhop schema "{schema}" is at version ', @stored_version,
                    N', but migration {Version} applies only to version {previous} or later: apply the migrations before it first.');
                THROW 50000, @guard_message, 1;
            END;
            """);
    }
}
