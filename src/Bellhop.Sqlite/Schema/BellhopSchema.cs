using System.Globalization;
using System.Text;

namespace Bellhop.Sqlite.Schema;

/// <summary>
/// Exports the SQL that creates and upgrades Bellhop's SQLite tables, for a DBA who applies it by hand instead of letting
/// the node migrate at startup (<c>Bellhop:AutoMigrate</c> false).
/// </summary>
public static class BellhopSchema
{
    /// <summary>The provider name of SQLite, for <see cref="GetScript"/>.</summary>
    public const string Sqlite = "sqlite";

    /// <summary>
    /// Returns the exact SQL that brings Bellhop's tables from <paramref name="fromVersion"/> to the version this release
    /// expects: the same statements a node runs when it migrates, each migration in its own write transaction
    /// (<c>BEGIN IMMEDIATE</c>), so it is safe to apply while a node starts. Applying it again changes nothing.
    /// </summary>
    /// <remarks>
    /// The script first turns on write-ahead logging, which the store needs so that reads run beside a write; it cannot
    /// run inside a transaction, and stays set in the database file. Apply the whole script to the database file and
    /// stop at the first error, for example with <c>sqlite3 -bail &lt;database file&gt; &lt; script.sql</c>. A migration
    /// that fails changes nothing, and those before it stay applied.
    /// </remarks>
    /// <param name="provider">The database: <see cref="Sqlite"/>, in any case.</param>
    /// <param name="fromVersion">
    /// The stored schema version, as a node's start failure reports it; 0 for a database with no Bellhop tables. At the
    /// expected version the script applies nothing.
    /// </param>
    /// <param name="tablePrefix">The prefix of the table names, as given to <c>UseSqlite</c>; "bellhop" by default.</param>
    /// <returns>The script.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="provider"/> or <paramref name="tablePrefix"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="provider"/> is not a known provider, or <paramref name="tablePrefix"/> is not a valid prefix.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="fromVersion"/> is negative, or newer than the version this release expects.
    /// </exception>
    public static string GetScript(string provider, int fromVersion, string tablePrefix = TablePrefix.Default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(tablePrefix);
        if (!string.Equals(provider, Sqlite, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"The provider is \"{provider}\"; Bellhop.Sqlite exports scripts for \"{Sqlite}\" only.", nameof(provider));
        }

        if (!TablePrefix.IsValid(tablePrefix))
        {
            throw new ArgumentException($"The table prefix is \"{tablePrefix}\"; {TablePrefix.Rule}.", nameof(tablePrefix));
        }

        var expected = EmbeddedMigrations.ExpectedVersion;
        ArgumentOutOfRangeException.ThrowIfNegative(fromVersion);
        if (fromVersion > expected)
        {
            throw new ArgumentOutOfRangeException(
                nameof(fromVersion),
                fromVersion,
                $"Version {fromVersion} is newer than version {expected}, which this release of Bellhop.Sqlite " +
                "expects, so it has no script for it. Use the release that migrated the schema, or a later one.");
        }

        return Build(tablePrefix, fromVersion, expected);
    }

    private static string Build(string tablePrefix, int fromVersion, int expected)
    {
        var script = new StringBuilder();
        script.Append(CultureInfo.InvariantCulture, $"-- Bellhop tables \"{tablePrefix}_*\" for SQLite, from version {fromVersion} to version {expected}.\n");
        script.Append("-- Each migration runs in its own write transaction, as a node's migration does.\n");
        script.Append("-- Apply the whole script and stop at the first error: sqlite3 -bail <database file> < <script file>\n");

        var migrations = EmbeddedMigrations.After(fromVersion).ToList();
        if (migrations.Count == 0)
        {
            script.Append(CultureInfo.InvariantCulture, $"-- The schema is at version {expected} already: there is nothing to apply.\n");
            return script.ToString();
        }

        script.Append("\n-- Write-ahead logging, so reads run beside a write. It cannot run in a transaction, and stays set in the file.\n");
        script.Append("PRAGMA journal_mode = WAL;\n");
        foreach (var migration in migrations)
        {
            script.Append(CultureInfo.InvariantCulture, $"\n-- Migration {migration.Version}: {migration.Description}.\n");
            script.Append("BEGIN IMMEDIATE;\n\n");
            script.Append(migration.Render(tablePrefix));
            script.Append("\nCOMMIT;\n");
        }

        return script.ToString();
    }
}
