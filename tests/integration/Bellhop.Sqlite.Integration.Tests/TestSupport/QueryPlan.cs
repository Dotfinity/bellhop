using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Bellhop.Sqlite.Tests.TestSupport;

/// <summary>SQLite's plan for one of the store's statements, as <c>EXPLAIN QUERY PLAN</c> gives it.</summary>
internal static partial class QueryPlan
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The detail of each step of <paramref name="sql"/>'s plan on the test database, in SQLite's order. Every parameter
    /// is bound to null, which SQLite's planner does not look at.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ExplainAsync(SqliteTestDatabase db, string sql)
    {
        await using var connection = await db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        foreach (var name in Parameter().Matches(sql).Select(m => m.Value).Distinct(StringComparer.Ordinal))
        {
            command.Parameters.AddWithValue(name, DBNull.Value);
        }

        var steps = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            steps.Add(reader.GetString(3));
        }

        return steps;
    }

    [GeneratedRegex("@[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex Parameter();
}
