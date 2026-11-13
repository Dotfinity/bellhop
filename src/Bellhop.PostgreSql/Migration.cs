using System.Globalization;

namespace Bellhop.PostgreSql;

/// <summary>
/// One embedded schema migration: the SQL that brings a schema from the version before it to <see cref="Version"/>.
/// </summary>
/// <param name="Version">The schema version the migration brings the store to.</param>
/// <param name="Description">What it changes, for the startup log and the script's comments.</param>
/// <param name="Template">The migration's SQL, with <c>{schema}</c> where the quoted schema name goes.</param>
internal sealed record Migration(int Version, string Description, string Template)
{
    private const string SchemaPlaceholder = "{schema}";

    /// <summary>
    /// The exact SQL a node runs for this migration inside one transaction, and that the DBA script holds: the
    /// migration and the stamp of its version. Every statement is idempotent, so running it again changes nothing.
    /// </summary>
    public string Render(string schema)
    {
        var quoted = SchemaName.Quote(schema);
        var stamp = string.Create(
            CultureInfo.InvariantCulture,
            $"UPDATE {quoted}.store_state SET schema_version = {Version} WHERE schema_version < {Version};");
        return $"{Template.Replace(SchemaPlaceholder, quoted, StringComparison.Ordinal).TrimEnd()}\n\n{stamp}\n";
    }
}
