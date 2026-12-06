using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Bellhop.Packaging.Tests.Schema;
using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.TestSupport;

/// <summary>
/// One schema read from SQL Server's catalog (sys.*) as the lines <see cref="SchemaCompatibility"/> compares: its tables,
/// columns with their defaults, indexes (primary keys and unique constraints among them), check and foreign key
/// constraints, sequences, modules (views, procedures, functions, triggers) and types, and the stored schema version,
/// with the schema's name left out of every definition. A rowversion column is written as such, since the database
/// fills it.
/// </summary>
public static partial class CompatibilitySnapshot
{
    private const string _columns =
        """
        SELECT t.name, c.name, ty.name, c.max_length, c.precision, c.scale, c.is_nullable, dc.definition,
               c.is_identity, CAST(ic.seed_value AS nvarchar(40)), CAST(ic.increment_value AS nvarchar(40)),
               cc.definition, cc.is_persisted, c.collation_name, c.is_rowguidcol
        FROM sys.columns c
        JOIN sys.tables t ON t.object_id = c.object_id
        JOIN sys.types ty ON ty.user_type_id = c.user_type_id
        LEFT JOIN sys.identity_columns ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
        LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
        LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id
        WHERE t.schema_id = SCHEMA_ID(@schema)
        """;

    private const string _indexes =
        """
        SELECT t.name, i.name, i.is_unique, i.type_desc, i.is_primary_key, i.is_unique_constraint, i.filter_definition, i.ignore_dup_key,
               (SELECT STRING_AGG(CONCAT(COL_NAME(ic.object_id, ic.column_id), CASE WHEN ic.is_descending_key = 1 THEN N' DESC' ELSE N'' END), N', ')
                       WITHIN GROUP (ORDER BY ic.key_ordinal)
                FROM sys.index_columns ic
                WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0 AND ic.key_ordinal > 0),
               (SELECT STRING_AGG(COL_NAME(ic.object_id, ic.column_id), N', ') WITHIN GROUP (ORDER BY ic.column_id)
                FROM sys.index_columns ic
                WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1)
        FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id
        WHERE t.schema_id = SCHEMA_ID(@schema) AND i.type > 0
        """;

    private const string _checks =
        """
        SELECT t.name, ck.name, COL_NAME(ck.parent_object_id, ck.parent_column_id), ck.definition, ck.is_disabled, ck.is_not_trusted
        FROM sys.check_constraints ck JOIN sys.tables t ON t.object_id = ck.parent_object_id
        WHERE t.schema_id = SCHEMA_ID(@schema)
        """;

    private const string _foreignKeys =
        """
        SELECT t.name, fk.name, OBJECT_NAME(fk.referenced_object_id), fk.delete_referential_action_desc, fk.update_referential_action_desc,
               (SELECT STRING_AGG(COL_NAME(fkc.parent_object_id, fkc.parent_column_id), N', ') WITHIN GROUP (ORDER BY fkc.constraint_column_id)
                FROM sys.foreign_key_columns fkc WHERE fkc.constraint_object_id = fk.object_id),
               (SELECT STRING_AGG(COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id), N', ') WITHIN GROUP (ORDER BY fkc.constraint_column_id)
                FROM sys.foreign_key_columns fkc WHERE fkc.constraint_object_id = fk.object_id),
               fk.is_disabled, fk.is_not_trusted
        FROM sys.foreign_keys fk JOIN sys.tables t ON t.object_id = fk.parent_object_id
        WHERE t.schema_id = SCHEMA_ID(@schema)
        """;

    private const string _sequences =
        """
        SELECT s.name, TYPE_NAME(s.user_type_id), CAST(s.start_value AS nvarchar(40)), CAST(s.increment AS nvarchar(40)),
               CAST(s.minimum_value AS nvarchar(40)), CAST(s.maximum_value AS nvarchar(40)), s.is_cycling
        FROM sys.sequences s
        WHERE s.schema_id = SCHEMA_ID(@schema)
        """;

    private const string _modules =
        """
        SELECT o.type, o.name, OBJECT_NAME(o.parent_object_id), m.definition
        FROM sys.objects o JOIN sys.sql_modules m ON m.object_id = o.object_id
        WHERE o.schema_id = SCHEMA_ID(@schema)
        """;

    private const string _types =
        """
        SELECT t.name, TYPE_NAME(t.system_type_id), t.max_length, t.precision, t.scale, t.is_table_type
        FROM sys.types t
        WHERE t.is_user_defined = 1 AND t.schema_id = SCHEMA_ID(@schema)
        """;

    public static async Task<IReadOnlyList<string>> ReadAsync(SqlConnection connection, string schema, CancellationToken ct)
    {
        var lines = new List<string>();
        string Clean(string definition) =>
            WhiteSpace().Replace(definition, " ").Trim().Replace($"[{schema}].", "", StringComparison.Ordinal).Replace($"{schema}.", "", StringComparison.Ordinal);

        lines.AddRange((await RowsAsync(connection, "SELECT t.name FROM sys.tables t WHERE t.schema_id = SCHEMA_ID(@schema)", schema, ct)).Select(r => $"table {r[0]}"));

        foreach (var c in await RowsAsync(connection, _columns, schema, ct))
        {
            var other = new List<string>();
            if (c[8] == "1")
            {
                other.Add($"identity({c[9]},{c[10]})");
            }

            if (c[11].Length > 0)
            {
                other.Add($"computed as {Clean(c[11])}{(c[12] == "1" ? " persisted" : "")}");
            }

            if (c[2] == "timestamp")
            {
                other.Add("rowversion");
            }

            if (c[13].Length > 0)
            {
                other.Add($"collate {c[13]}");
            }

            if (c[14] == "1")
            {
                other.Add("rowguidcol");
            }

            lines.Add(
                $"column {c[0]}.{c[1]} | {TypeName(c[2], c[3], c[4], c[5])} | {(c[6] == "1" ? "null" : "not null")} | " +
                $"{(c[7].Length == 0 ? "no default" : "default " + Clean(c[7]))}{(other.Count == 0 ? "" : " | " + string.Join(", ", other))}");
        }

        foreach (var i in await RowsAsync(connection, _indexes, schema, ct))
        {
            var rest = i[3].ToLowerInvariant()
                + (i[4] == "1" ? " primary key" : "")
                + (i[5] == "1" ? " unique constraint" : "")
                + (i[9].Length > 0 ? $" include ({i[9]})" : "")
                + (i[6].Length > 0 ? $" where {Clean(i[6])}" : "")
                + (i[7] == "1" ? " ignore dup key" : "");
            lines.Add($"index {i[0]}.{i[1]} | {(i[2] == "1" ? "unique" : "non-unique")} | {i[8]} | {rest}");
        }

        foreach (var k in await RowsAsync(connection, _checks, schema, ct))
        {
            lines.Add($"constraint {k[0]}.{k[1]} | {k[2]} | CHECK {Clean(k[3])}{Flags(k[4], k[5])}");
        }

        foreach (var f in await RowsAsync(connection, _foreignKeys, schema, ct))
        {
            lines.Add($"constraint {f[0]}.{f[1]} | {f[5]} | FOREIGN KEY ({f[5]}) REFERENCES {f[2]} ({f[6]}) ON DELETE {f[3]} ON UPDATE {f[4]}{Flags(f[7], f[8])}");
        }

        lines.AddRange((await RowsAsync(connection, _sequences, schema, ct))
            .Select(s => $"sequence {s[0]} | {s[1]} start {s[2]} increment {s[3]} min {s[4]} max {s[5]} cycle {s[6]}"));

        foreach (var m in await RowsAsync(connection, _modules, schema, ct))
        {
            var (kind, name) = m[0].Trim() switch
            {
                "TR" => ("trigger", $"{m[2]}.{m[1]}"),
                "V" => ("view", m[1]),
                "P" => ("procedure", m[1]),
                _ => ("function", m[1]),
            };
            lines.Add($"{kind} {name} | {Clean(m[3])}");
        }

        lines.AddRange((await RowsAsync(connection, _types, schema, ct))
            .Select(t => $"type {t[0]} | {(t[5] == "1" ? "table type" : TypeName(t[1], t[2], t[3], t[4]))}"));

        await using var exists = new SqlCommand("SELECT CASE WHEN OBJECT_ID(QUOTENAME(@schema) + N'.store_state', N'U') IS NULL THEN 0 ELSE 1 END", connection);
        exists.Parameters.Add(new SqlParameter("@schema", SqlDbType.NVarChar, 128) { Value = schema });
        if ((int)(await exists.ExecuteScalarAsync(ct))! == 1)
        {
            lines.AddRange((await RowsAsync(connection, $"SELECT schema_version FROM [{schema}].store_state", schema, ct)).Select(r => $"version {r[0]}"));
        }

        return [.. lines.Order(StringComparer.Ordinal)];
    }

    // A type as its declaration writes it: lengths in characters, max for the unbounded ones.
    private static string TypeName(string type, string maxLength, string precision, string scale)
    {
        var length = int.Parse(maxLength, CultureInfo.InvariantCulture);
        return type switch
        {
            "nvarchar" or "nchar" => $"{type}({(length == -1 ? "max" : (length / 2).ToString(CultureInfo.InvariantCulture))})",
            "varchar" or "char" or "varbinary" or "binary" => $"{type}({(length == -1 ? "max" : maxLength)})",
            "decimal" or "numeric" => $"{type}({precision},{scale})",
            "datetime2" or "datetimeoffset" or "time" => $"{type}({scale})",
            _ => type,
        };
    }

    private static string Flags(string disabled, string notTrusted) =>
        (disabled == "1" ? " disabled" : "") + (notTrusted == "1" ? " not trusted" : "");

    // Every row as text: null as empty, bit as 0 or 1.
    private static async Task<List<string[]>> RowsAsync(SqlConnection connection, string sql, string schema, CancellationToken ct)
    {
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add(new SqlParameter("@schema", SqlDbType.NVarChar, 128) { Value = schema });
        var rows = new List<string[]>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var row = new string[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = reader.GetValue(i) switch
                {
                    DBNull => "",
                    bool b => b ? "1" : "0",
                    var value => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
                };
            }

            rows.Add(row);
        }

        return rows;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
}
