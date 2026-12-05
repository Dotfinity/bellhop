using System.Globalization;
using System.Text;

namespace Bellhop.PostgreSql.Schema;

/// <summary>
/// Exports the SQL that creates and upgrades Bellhop's schema, for a DBA who applies it by hand instead of letting nodes
/// migrate at startup (<c>Bellhop:AutoMigrate</c> false).
/// </summary>
public static class BellhopSchema
{
    /// <summary>The provider name of PostgreSQL, for <see cref="GetScript"/>.</summary>
    public const string Postgres = "postgres";

    /// <summary>
    /// Returns the exact SQL that brings a Bellhop schema from <paramref name="fromVersion"/> to the version this release
    /// expects: the same statements a node runs when it migrates, each migration in its own transaction and under the
    /// same advisory lock, so it is safe to apply while nodes start. Applying it again changes nothing.
    /// </summary>
    /// <remarks>
    /// Apply the whole script and stop at the first error, for example with <c>psql -v ON_ERROR_STOP=1 -f</c>. A
    /// migration that fails changes nothing, and those before it stay applied. A script for a later version than the
    /// schema's fails at its first migration, so a migration is never skipped.
    /// </remarks>
    /// <param name="provider">The database: <see cref="Postgres"/>, in any case.</param>
    /// <param name="fromVersion">
    /// The stored schema version, as a node's start failure reports it; 0 for a database with no Bellhop schema. At
    /// the expected version the script applies nothing.
    /// </param>
    /// <param name="schema">The schema's name, as given to <c>UsePostgres</c>; "bellhop" by default.</param>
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
        if (!string.Equals(provider, Postgres, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"The provider is \"{provider}\"; Bellhop.PostgreSql exports scripts for \"{Postgres}\" only.", nameof(provider));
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
                $"Version {fromVersion} is newer than version {expected}, which this release of Bellhop.PostgreSql " +
                "expects, so it has no script for it. Use the release that migrated the schema, or a later one.");
        }

        return Build(schema, fromVersion, expected);
    }

    private static string Build(string schema, int fromVersion, int expected)
    {
        var script = new StringBuilder();
        script.Append(CultureInfo.InvariantCulture, $"-- Bellhop schema \"{schema}\" for PostgreSQL, from version {fromVersion} to version {expected}.\n");
        script.Append("-- Each migration runs in its own transaction under the advisory lock nodes take while they migrate.\n");
        script.Append("-- Apply the whole script and stop at the first error: psql -v ON_ERROR_STOP=1 -f <file>\n");

        var migrations = EmbeddedMigrations.After(fromVersion).ToList();
        if (migrations.Count == 0)
        {
            script.Append(CultureInfo.InvariantCulture, $"-- The schema is at version {expected} already: there is nothing to apply.\n");
            return script.ToString();
        }

        var lockKey = AdvisoryLockKey.Migration(schema);
        foreach (var migration in migrations)
        {
            script.Append(CultureInfo.InvariantCulture, $"\n-- Migration {migration.Version}: {migration.Description}.\n");
            script.Append("BEGIN;\n");
            script.Append(CultureInfo.InvariantCulture, $"SELECT pg_advisory_xact_lock({lockKey});\n\n");
            script.Append(migration.Render(schema));
            script.Append("\nCOMMIT;\n");
        }

        return script.ToString();
    }
}
