using Bellhop.Packaging.Tests.Schema;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// One schema read from PostgreSQL's catalog as the lines <see cref="SchemaCompatibility"/> compares: its tables,
/// columns, constraints, indexes, sequences, views, functions, triggers and types, and the stored schema version, with
/// the schema's name left out of every definition. NOT NULL constraints are the columns' nullability, and the sequences
/// of identity columns are the columns' identity.
/// </summary>
public static class CompatibilitySnapshot
{
    private const string _lines =
        """
        WITH s AS (SELECT oid FROM pg_namespace WHERE nspname = $1)
        SELECT 'table ' || c.relname
        FROM pg_class c WHERE c.relnamespace = (SELECT oid FROM s) AND c.relkind IN ('r', 'p')
        UNION ALL
        SELECT format('column %s.%s | %s | %s | %s%s', c.relname, a.attname, format_type(a.atttypid, a.atttypmod),
                      CASE WHEN a.attnotnull THEN 'not null' ELSE 'null' END,
                      CASE WHEN d.adbin IS NULL OR a.attgenerated <> '' THEN 'no default' ELSE 'default ' || pg_get_expr(d.adbin, d.adrelid) END,
                      CASE WHEN x.other = '' THEN '' ELSE ' | ' || x.other END)
        FROM pg_attribute a
        JOIN pg_class c ON c.oid = a.attrelid
        JOIN pg_type t ON t.oid = a.atttypid
        LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
        LEFT JOIN pg_collation co ON co.oid = a.attcollation
        CROSS JOIN LATERAL (SELECT concat_ws(', ',
            CASE a.attidentity WHEN 'a' THEN 'identity always' WHEN 'd' THEN 'identity by default' END,
            CASE WHEN a.attgenerated <> '' THEN format('generated always as (%s) %s', pg_get_expr(d.adbin, d.adrelid),
                                                CASE a.attgenerated WHEN 's' THEN 'stored' ELSE 'virtual' END) END,
            CASE WHEN a.attcollation <> t.typcollation THEN 'collation ' || quote_ident(co.collname) END) AS other) x
        WHERE c.relnamespace = (SELECT oid FROM s) AND c.relkind IN ('r', 'p') AND a.attnum > 0 AND NOT a.attisdropped
        UNION ALL
        SELECT format('constraint %s.%s | %s | %s', c.relname, con.conname,
                      coalesce((SELECT string_agg(a.attname, ', ' ORDER BY k.position)
                                FROM unnest(con.conkey) WITH ORDINALITY AS k(attnum, position)
                                JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum), ''),
                      pg_get_constraintdef(con.oid))
        FROM pg_constraint con JOIN pg_class c ON c.oid = con.conrelid
        WHERE c.relnamespace = (SELECT oid FROM s) AND con.contype <> 'n'
        UNION ALL
        SELECT format('index %s.%s | %s | %s', t.relname, ic.relname, CASE WHEN i.indisunique THEN 'unique' ELSE 'non-unique' END,
                      pg_get_indexdef(i.indexrelid))
        FROM pg_index i JOIN pg_class ic ON ic.oid = i.indexrelid JOIN pg_class t ON t.oid = i.indrelid
        WHERE ic.relnamespace = (SELECT oid FROM s)
        UNION ALL
        SELECT format('sequence %s | %s start %s min %s max %s increment %s cycle %s', q.sequencename, q.data_type, q.start_value,
                      q.min_value, q.max_value, q.increment_by, q.cycle)
        FROM pg_sequences q JOIN pg_class c ON c.relname = q.sequencename AND c.relnamespace = (SELECT oid FROM s)
        WHERE q.schemaname = $1
          AND NOT EXISTS (SELECT 1 FROM pg_depend dep WHERE dep.classid = 'pg_class'::regclass AND dep.objid = c.oid AND dep.deptype = 'i')
        UNION ALL
        SELECT format('view %s | %s', c.relname, pg_get_viewdef(c.oid))
        FROM pg_class c WHERE c.relnamespace = (SELECT oid FROM s) AND c.relkind IN ('v', 'm')
        UNION ALL
        SELECT format('function %s(%s) | %s', p.proname, pg_get_function_identity_arguments(p.oid), pg_get_functiondef(p.oid))
        FROM pg_proc p WHERE p.pronamespace = (SELECT oid FROM s) AND p.prokind IN ('f', 'p')
        UNION ALL
        SELECT format('trigger %s.%s | %s', c.relname, tg.tgname, pg_get_triggerdef(tg.oid))
        FROM pg_trigger tg JOIN pg_class c ON c.oid = tg.tgrelid
        WHERE c.relnamespace = (SELECT oid FROM s) AND NOT tg.tgisinternal
        UNION ALL
        SELECT format('type %s | %s', t.typname,
                      CASE t.typtype
                          WHEN 'e' THEN 'enum (' || (SELECT string_agg(quote_literal(e.enumlabel), ', ' ORDER BY e.enumsortorder) FROM pg_enum e WHERE e.enumtypid = t.oid) || ')'
                          WHEN 'd' THEN 'domain ' || format_type(t.typbasetype, t.typtypmod)
                          WHEN 'r' THEN 'range'
                          ELSE 'composite' END)
        FROM pg_type t
        WHERE t.typnamespace = (SELECT oid FROM s)
          AND (t.typtype IN ('e', 'd', 'r') OR (t.typtype = 'c' AND (SELECT relkind FROM pg_class WHERE oid = t.typrelid) = 'c'))
        """;

    public static async Task<IReadOnlyList<string>> ReadAsync(NpgsqlConnection connection, string schema, CancellationToken ct)
    {
        // With only the catalog on the search path, every definition names its schema, which is then left out.
        await using (var path = new NpgsqlCommand("SET search_path TO pg_catalog", connection))
        {
            await path.ExecuteNonQueryAsync(ct);
        }

        var lines = new List<string>();
        await using (var command = new NpgsqlCommand(_lines, connection))
        {
            command.Parameters.AddWithValue(schema);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var line = reader.GetString(0).Replace($"\"{schema}\".", "", StringComparison.Ordinal).Replace($"{schema}.", "", StringComparison.Ordinal);
                lines.Add(line.StartsWith("index ", StringComparison.Ordinal) ? IndexLine(line) : line);
            }
        }

        await using var exists = new NpgsqlCommand($"SELECT to_regclass('\"{schema}\".store_state') IS NOT NULL", connection);
        if ((bool)(await exists.ExecuteScalarAsync(ct))!)
        {
            await using var version = new NpgsqlCommand($"SELECT 'version ' || schema_version FROM \"{schema}\".store_state", connection);
            lines.Add((string)(await version.ExecuteScalarAsync(ct))!);
        }

        return [.. lines.Order(StringComparer.Ordinal)];
    }

    // "index t.i | unique | CREATE ... USING btree (keys) INCLUDE (...) WHERE ..." as "index t.i | unique | keys | using btree INCLUDE (...) WHERE ...".
    private static string IndexLine(string line)
    {
        var parts = line.Split(" | ", 3);
        var definition = parts[2];
        var method = definition.IndexOf(" USING ", StringComparison.Ordinal);
        var open = definition.IndexOf('(', method);
        var close = open;
        for (var depth = 0; ; close++)
        {
            depth += definition[close] switch { '(' => 1, ')' => -1, _ => 0 };
            if (depth == 0)
            {
                break;
            }
        }

        var rest = $"using {definition[(method + 7)..open].Trim()} {definition[(close + 1)..].Trim()}".Trim();
        return $"{parts[0]} | {parts[1]} | {definition[(open + 1)..close]} | {rest}";
    }
}
