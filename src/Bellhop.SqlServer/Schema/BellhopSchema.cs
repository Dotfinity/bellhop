using System.Globalization;
using System.Text;

namespace Bellhop.SqlServer.Schema;

/// <summary>
/// Exports the SQL that creates and upgrades Bellhop's schema, for a DBA who applies it by hand instead of letting nodes
/// migrate at startup (<c>Bellhop:AutoMigrate</c> false).
/// </summary>
public static class BellhopSchema
{
    /// <summary>The provider name of SQL Server, for <see cref="GetScript"/>.</summary>
    public const string SqlServer = "sqlserver";

    /// <summary>
    /// Returns the exact SQL that brings a Bellhop schema from <paramref name="fromVersion"/> to the version this release
    /// expects: the same statements a node runs when it migrates, each migration in its own transaction and under the
    /// same application lock, so it is safe to apply while nodes start. Applying it again changes nothing.
    /// </summary>
    /// <remarks>
    /// The script is a series of batches separated by <c>GO</c>. Apply the whole script and stop at the first error, for
    /// example with <c>sqlcmd -b -i</c>. A migration that fails changes nothing, and those before it stay applied. A
    /// script for a later version than the schema's fails at its first migration, so a migration is never skipped.
    /// </remarks>
    /// <param name="provider">The database: <see cref="SqlServer"/>, in any case.</param>
    /// <param name="fromVersion">
    /// The stored schema version, as a node's start failure reports it; 0 for a database with no Bellhop schema. At
    /// the expected version the script applies nothing.
    /// </param>
    /// <param name="schema">The schema's name, as given to <c>UseSqlServer</c>; "bellhop" by default.</param>
    /// <returns>The script.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="provider"/> or <paramref name="schema"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="provider"/> is not a known provider, or <paramref name="schema"/> is not a valid schema name.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="fromVersion"/> is negative, or newer than the version this release expects.
    /// </exception>
    public static string GetScript(string provider, int fromVersion, string schema = SchemaName.Default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(schema);
        if (!string.Equals(provider, SqlServer, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"The provider is \"{provider}\"; Bellhop.SqlServer exports scripts for \"{SqlServer}\" only.", nameof(provider));
        }

        if (!SchemaName.IsValid(schema))
        {
            throw new ArgumentException($"The schema name is \"{schema}\"; {SchemaName.Rule}.", nameof(schema));
        }

        var expected = EmbeddedMigrations.ExpectedVersion;
        ArgumentOutOfRangeException.ThrowIfNegative(fromVersion);
        if (fromVersion > expected)
        {
            throw new ArgumentOutOfRangeException(
                nameof(fromVersion),
                fromVersion,
                $"Version {fromVersion} is newer than version {expected}, which this release of Bellhop.SqlServer " +
                "expects, so it has no script for it. Use the release that migrated the schema, or a later one.");
        }

        return Build(schema, fromVersion, expected);
    }

    private static string Build(string schema, int fromVersion, int expected)
    {
        var script = new StringBuilder();
        script.Append(CultureInfo.InvariantCulture, $"-- Bellhop schema \"{schema}\" for SQL Server, from version {fromVersion} to version {expected}.\n");
        script.Append("-- Each migration runs in its own transaction under the application lock nodes take while they migrate.\n");
        script.Append("-- Apply the whole script and stop at the first error: sqlcmd -b -i <file>\n");

        var migrations = EmbeddedMigrations.After(fromVersion).ToList();
        if (migrations.Count == 0)
        {
            script.Append(CultureInfo.InvariantCulture, $"-- The schema is at version {expected} already: there is nothing to apply.\n");
            return script.ToString();
        }

        // The options last for the session. XACT_ABORT rolls the whole transaction back at the first error, so a failed
        // migration leaves nothing behind; the others are the ones filtered and computed-column indexes need, which
        // sqlcmd does not all set (QUOTED_IDENTIFIER is off there unless -I is given).
        script.Append("\nSET XACT_ABORT ON;\n");
        script.Append("SET ANSI_NULLS, ANSI_PADDING, ANSI_WARNINGS, ARITHABORT, CONCAT_NULL_YIELDS_NULL, QUOTED_IDENTIFIER ON;\n");
        script.Append("SET NUMERIC_ROUNDABORT OFF;\n");
        script.Append("GO\n");

        // The lock is the transaction's, so it ends with the commit or the rollback.
        var resource = AppLockResource.Migration(schema);
        foreach (var migration in migrations)
        {
            script.Append(CultureInfo.InvariantCulture, $"\n-- Migration {migration.Version}: {migration.Description}.\n");
            script.Append("BEGIN TRANSACTION;\n");
            script.Append("DECLARE @lock_result int;\n");
            script.Append(CultureInfo.InvariantCulture, $"EXEC @lock_result = sp_getapplock @Resource = N'{resource}', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = -1;\n");
            script.Append(CultureInfo.InvariantCulture, $"IF @lock_result < 0 THROW 50000, N'The migration lock of the Bellhop schema \"{schema}\" was not granted.', 1;\n\n");
            script.Append(migration.Render(schema));
            script.Append("\nCOMMIT TRANSACTION;\nGO\n");
        }

        return script.ToString();
    }
}
