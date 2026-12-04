using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Bellhop.Packaging.Tests.Schema;
using Microsoft.Data.Sqlite;

namespace Bellhop.Sqlite.Tests.TestSupport;

/// <summary>
/// The tables of one prefix read from SQLite's catalog (sqlite_master and the table, index and foreign key pragmas) as the
/// lines <see cref="SchemaCompatibility"/> compares, names without the prefix. SQLite keeps no catalog of CHECK
/// constraints, so they are read from each table's stored CREATE statement and named by their expression; nor do its
/// pragmas name the expressions an index keys, which are read from the CREATE INDEX statement. A column's collation is
/// not compared, since only the CREATE TABLE statement holds it. Triggers are named after their table.
/// </summary>
internal static partial class CompatibilitySnapshot
{
    public static async Task<IReadOnlyList<string>> ReadAsync(SqliteConnection connection, string prefix, CancellationToken ct)
    {
        var lines = new List<string>();
        var objects = await RowsAsync(
            connection,
            """
            SELECT type, name, sql, tbl_name FROM sqlite_master
            WHERE substr(name, 1, length($prefix) + 1) = $prefix || '_' OR (type = 'trigger' AND substr(tbl_name, 1, length($prefix) + 1) = $prefix || '_')
            ORDER BY type, name
            """,
            ct,
            ("$prefix", prefix));
        string Short(string name) => name.StartsWith(prefix + "_", StringComparison.Ordinal) ? name[(prefix.Length + 1)..] : name;

        foreach (var table in objects.Where(o => o[0] == "table"))
        {
            var (name, sql) = (table[1], table[2]);
            var shortName = Short(name);
            lines.Add($"table {shortName}");
            var autoincrement = Autoincrement().IsMatch(sql);
            var columns = await RowsAsync(connection, "SELECT name, type, \"notnull\", dflt_value, pk, hidden FROM pragma_table_xinfo($table) ORDER BY cid", ct, ("$table", name));
            var primaryKey = columns.Where(c => c[4] != "0").OrderBy(c => int.Parse(c[4], CultureInfo.InvariantCulture)).Select(c => c[0]).ToList();
            foreach (var column in columns)
            {
                var other = new List<string>();
                if (autoincrement && primaryKey is [var only] && only == column[0])
                {
                    other.Add("autoincrement");
                }

                if (column[5] is "2" or "3")
                {
                    other.Add(column[5] == "2" ? "generated virtual" : "generated stored");
                }

                lines.Add(
                    $"column {shortName}.{column[0]} | {column[1]} | {(column[2] == "1" ? "not null" : "null")} | " +
                    $"{(column[3].Length == 0 ? "no default" : "default " + column[3])}{(other.Count == 0 ? "" : " | " + string.Join(", ", other))}");
            }

            if (primaryKey.Count > 0)
            {
                var keys = string.Join(", ", primaryKey);
                lines.Add($"constraint {shortName}.primary key | {keys} | PRIMARY KEY ({keys})");
            }

            foreach (var index in await RowsAsync(connection, "SELECT name, \"unique\", origin, partial FROM pragma_index_list($table) WHERE origin <> 'pk'", ct, ("$table", name)))
            {
                var keyRows = await RowsAsync(
                    connection, "SELECT name, \"desc\", coll, cid FROM pragma_index_xinfo($index) WHERE key = 1 ORDER BY seqno", ct, ("$index", index[0]));
                var keys = string.Join(", ", keyRows.Select(k => k[0] + (k[1] == "1" ? " DESC" : "") + (k[2] == "BINARY" ? "" : " COLLATE " + k[2])));
                var unique = index[1] == "1" ? "unique" : "non-unique";
                if (index[2] == "u")
                {
                    // A UNIQUE constraint's index is named by its position in the table; its columns name it here.
                    lines.Add($"index {shortName}.unique ({keys}) | {unique} | {keys} | unique constraint");
                    continue;
                }

                // The pragma names no expression a key indexes: those keys are read as the CREATE INDEX statement writes them.
                var indexSql = objects.Single(o => o[0] == "index" && o[1] == index[0])[2];
                if (keyRows.Any(k => k[3] == "-2"))
                {
                    keys = KeyList(indexSql);
                }

                var predicate = Predicate().Match(indexSql);
                lines.Add($"index {shortName}.{Short(index[0])} | {unique} | {keys} | {(index[3] == "1" && predicate.Success ? "where " + Fold(predicate.Groups["predicate"].Value) : "all rows")}");
            }

            foreach (var key in (await RowsAsync(connection, "SELECT id, \"table\", \"from\", coalesce(\"to\", ''), on_update, on_delete FROM pragma_foreign_key_list($table) ORDER BY id, seq", ct, ("$table", name)))
                .GroupBy(k => k[0]))
            {
                var from = string.Join(", ", key.Select(k => k[2]));
                var to = string.Join(", ", key.Select(k => k[3]));
                var first = key.First();
                lines.Add($"constraint {shortName}.foreign key ({from}) | {from} | REFERENCES {Short(first[1])} ({to}) ON UPDATE {first[4]} ON DELETE {first[5]}");
            }

            foreach (var check in Checks(sql))
            {
                lines.Add($"constraint {shortName}.check ({check}) |  | CHECK ({check})");
            }
        }

        foreach (var other in objects.Where(o => o[0] is "view" or "trigger"))
        {
            var objectName = other[0] == "trigger" ? $"{Short(other[3])}.{Short(other[1])}" : Short(other[1]);
            lines.Add($"{other[0]} {objectName} | {Fold(other[2]).Replace(prefix + "_", "", StringComparison.Ordinal)}");
        }

        if (objects.Any(o => o[0] == "table" && o[1] == $"{prefix}_store_state"))
        {
            lines.AddRange((await RowsAsync(connection, $"SELECT schema_version FROM \"{prefix}_store_state\"", ct)).Select(r => $"version {r[0]}"));
        }

        if (objects.Any(o => o[0] == "table" && o[1] == $"{prefix}_counters"))
        {
            lines.AddRange((await RowsAsync(connection, $"SELECT name FROM \"{prefix}_counters\"", ct)).Select(r => $"counter {r[0]}"));
        }

        return [.. lines.Order(StringComparer.Ordinal)];
    }

    // The key list of a CREATE INDEX statement, between the parentheses after its table, white space folded.
    private static string KeyList(string createIndex)
    {
        var start = IndexedTable().Match(createIndex);
        var open = start.Index + start.Length;
        var close = open;
        for (var depth = 1; depth > 0; close++)
        {
            depth += createIndex[close] switch { '(' => 1, ')' => -1, _ => 0 };
        }

        return Fold(createIndex[open..(close - 1)]);
    }

    // The expression of every CHECK in a CREATE TABLE statement, comments left out and white space folded.
    private static IEnumerable<string> Checks(string sql)
    {
        var text = WithoutComments(sql);
        foreach (Match check in CheckKeyword().Matches(text))
        {
            var start = check.Index + check.Length;
            var depth = 1;
            var end = start;
            while (depth > 0)
            {
                depth += text[end] switch { '(' => 1, ')' => -1, _ => 0 };
                end++;
            }

            yield return Fold(text[start..(end - 1)]);
        }
    }

    private static string WithoutComments(string sql)
    {
        var text = new StringBuilder(sql.Length);
        for (var i = 0; i < sql.Length; i++)
        {
            if (sql[i] is '\'' or '"')
            {
                var close = sql.IndexOf(sql[i], i + 1);
                close = close < 0 ? sql.Length - 1 : close;
                text.Append(sql, i, close - i + 1);
                i = close;
            }
            else if (sql[i] == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                var newline = sql.IndexOf('\n', i);
                i = newline < 0 ? sql.Length : newline - 1;
            }
            else if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                var close = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = close < 0 ? sql.Length : close + 1;
            }
            else
            {
                text.Append(sql[i]);
            }
        }

        return text.ToString();
    }

    private static string Fold(string text) => WhiteSpace().Replace(text, " ").Trim();

    private static async Task<List<string[]>> RowsAsync(SqliteConnection connection, string sql, CancellationToken ct, params (string Name, string Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var rows = new List<string[]>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var row = new string[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? "";
            }

            rows.Add(row);
        }

        return rows;
    }

    [GeneratedRegex(@"\bAUTOINCREMENT\b", RegexOptions.IgnoreCase)]
    private static partial Regex Autoincrement();

    [GeneratedRegex(@"\bON\s+(""[^""]*""|[^\s(]+)\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex IndexedTable();

    [GeneratedRegex(@"\bCHECK\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex CheckKeyword();

    [GeneratedRegex(@"\)\s*WHERE\s+(?<predicate>.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Predicate();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
}
