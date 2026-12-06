using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// A schema diff by catalog: every relation, column, constraint, index and sequence of one schema, and the store's state
/// row, as sorted lines. Two databases whose snapshots are equal have the same schema. The schema's own name is written
/// as <c>&lt;schema&gt;</c>, so schemas of different names compare too.
/// </summary>
public static class SchemaSnapshot
{
    public const string SchemaToken = "<schema>";

    private const string _snapshot =
        """
        SELECT format('relation %s %s owner-is-current-user=%s', c.relkind, c.relname, c.relowner = (SELECT oid FROM pg_roles WHERE rolname = current_user))
        FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = $1
        UNION ALL
        SELECT format('column %s.%s #%s %s not-null=%s default=%s collation=%s identity=%s',
                      c.relname, a.attname, a.attnum, format_type(a.atttypid, a.atttypmod), a.attnotnull,
                      pg_get_expr(d.adbin, d.adrelid), co.collname, a.attidentity)
        FROM pg_attribute a
        JOIN pg_class c ON c.oid = a.attrelid
        JOIN pg_namespace n ON n.oid = c.relnamespace
        LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
        LEFT JOIN pg_collation co ON co.oid = a.attcollation AND a.attcollation <> 0
        WHERE n.nspname = $1 AND c.relkind IN ('r', 'p') AND a.attnum > 0 AND NOT a.attisdropped
        UNION ALL
        SELECT format('constraint %s.%s %s', c.relname, con.conname, pg_get_constraintdef(con.oid))
        FROM pg_constraint con JOIN pg_class c ON c.oid = con.conrelid JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = $1
        UNION ALL
        SELECT format('index %s', pg_get_indexdef(i.indexrelid))
        FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = $1
        UNION ALL
        SELECT format('sequence %s %s start=%s min=%s max=%s increment=%s cycle=%s cache=%s',
                      s.sequencename, s.data_type, s.start_value, s.min_value, s.max_value, s.increment_by, s.cycle, s.cache_size)
        FROM pg_sequences s
        WHERE s.schemaname = $1
        UNION ALL
        SELECT format('schema owner-is-current-user=%s', n.nspowner = (SELECT oid FROM pg_roles WHERE rolname = current_user))
        FROM pg_namespace n
        WHERE n.nspname = $1
        """;

    private const string _outside =
        """
        WITH foreign_namespaces AS (
            SELECT oid, nspname FROM pg_namespace
            WHERE nspname NOT IN ('pg_catalog', 'information_schema', 'pg_toast', $1)
              AND nspname NOT LIKE 'pg\_temp\_%' AND nspname NOT LIKE 'pg\_toast\_temp\_%'
        )
        SELECT format('relation %s %s.%s', c.relkind, n.nspname, c.relname) FROM pg_class c JOIN foreign_namespaces n ON n.oid = c.relnamespace
        UNION ALL
        SELECT format('function %s.%s', n.nspname, p.proname) FROM pg_proc p JOIN foreign_namespaces n ON n.oid = p.pronamespace
        UNION ALL
        SELECT format('type %s.%s', n.nspname, t.typname) FROM pg_type t JOIN foreign_namespaces n ON n.oid = t.typnamespace
        UNION ALL
        SELECT format('schema %s', n.nspname) FROM foreign_namespaces n WHERE n.nspname <> 'public'
        UNION ALL
        SELECT format('extension %s', extname) FROM pg_extension WHERE extname <> 'plpgsql'
        """;

    public static async Task<IReadOnlyList<string>> ReadAsync(NpgsqlConnection connection, string schema, CancellationToken ct)
    {
        // With only the catalog on the search path, every definition names its schema, whatever the session's user.
        await using (var path = new NpgsqlCommand("SET search_path TO pg_catalog", connection))
        {
            await path.ExecuteNonQueryAsync(ct);
        }

        var lines = await ReadLinesAsync(connection, _snapshot, schema, ct);
        await using var exists = new NpgsqlCommand($"SELECT to_regclass('\"{schema}\".store_state') IS NOT NULL", connection);
        if ((bool)(await exists.ExecuteScalarAsync(ct))!)
        {
            await using var state = new NpgsqlCommand($"SELECT format('state version=%s maintenance=%s', schema_version, maintenance_on) FROM \"{schema}\".store_state", connection);
            await using var reader = await state.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                lines.Add(reader.GetString(0));
            }
        }

        return lines
            .Select(l => l.Replace($"\"{schema}\".", SchemaToken + ".", StringComparison.Ordinal).Replace($"{schema}.", SchemaToken + ".", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The lines only one snapshot has: "+" for <paramref name="actual"/>'s, "-" for <paramref name="expected"/>'s.</summary>
    public static IReadOnlyList<string> Diff(IReadOnlyList<string> actual, IReadOnlyList<string> expected) =>
        [
            .. actual.Except(expected, StringComparer.Ordinal).Select(l => "+ " + l),
            .. expected.Except(actual, StringComparer.Ordinal).Select(l => "- " + l),
        ];

    /// <summary>The type of every column of the schema's tables, keyed by <c>table.column</c>, as <c>format_type</c> writes it.</summary>
    public static async Task<IReadOnlyDictionary<string, string>> ColumnTypesAsync(NpgsqlConnection connection, string schema, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT c.relname || '.' || a.attname, format_type(a.atttypid, a.atttypmod)
            FROM pg_attribute a
            JOIN pg_class c ON c.oid = a.attrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = $1 AND c.relkind IN ('r', 'p') AND a.attnum > 0 AND NOT a.attisdropped
            """,
            connection);
        command.Parameters.AddWithValue(schema);
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            types.Add(reader.GetString(0), reader.GetString(1));
        }

        return types;
    }

    public static async Task<IReadOnlyList<string>> ObjectsOutsideAsync(NpgsqlConnection connection, string schema, CancellationToken ct) =>
        (await ReadLinesAsync(connection, _outside, schema, ct)).Order(StringComparer.Ordinal).ToList();

    private static async Task<List<string>> ReadLinesAsync(NpgsqlConnection connection, string sql, string schema, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(schema);
        var lines = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            lines.Add(reader.GetString(0));
        }

        return lines;
    }
}
