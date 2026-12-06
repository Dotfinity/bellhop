using System.Data;
using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.TestSupport;

/// <summary>
/// A schema diff by catalog: every object, column, default, constraint, index and sequence of one schema, and the
/// store's state row, as sorted lines. Two databases whose snapshots are equal have the same schema. The schema's own
/// name is written as <c>&lt;schema&gt;</c>, so schemas of different names compare too.
/// </summary>
public static class SchemaSnapshot
{
    public const string SchemaToken = "<schema>";

    private const string _snapshot =
        """
        DECLARE @schema_id int = SCHEMA_ID(@schema);
        SELECT CONCAT(N'object ', o.type_desc COLLATE DATABASE_DEFAULT, N' ', OBJECT_NAME(o.parent_object_id), N'.', o.name)
        FROM sys.objects o
        WHERE o.schema_id = @schema_id
        UNION ALL
        SELECT CONCAT(N'column ', t.name, N'.', c.name, N' #', c.column_id, N' ', ty.name,
                      N'(', c.max_length, N',', c.precision, N',', c.scale, N') nullable=', c.is_nullable,
                      N' collation=', c.collation_name COLLATE DATABASE_DEFAULT, N' identity=', c.is_identity,
                      N' identity-seed=', CAST(ic.seed_value AS nvarchar(40)), N' identity-increment=', CAST(ic.increment_value AS nvarchar(40)),
                      N' computed=', cc.definition, N' persisted=', cc.is_persisted,
                      N' default=', dc.name, N' ', dc.definition, N' rowguid=', c.is_rowguidcol)
        FROM sys.columns c
        JOIN sys.tables t ON t.object_id = c.object_id
        JOIN sys.types ty ON ty.user_type_id = c.user_type_id
        LEFT JOIN sys.identity_columns ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
        LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
        LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id
        WHERE t.schema_id = @schema_id
        UNION ALL
        SELECT CONCAT(N'check ', t.name, N'.', ck.name, N' ', ck.definition, N' disabled=', ck.is_disabled, N' trusted=', 1 - ck.is_not_trusted)
        FROM sys.check_constraints ck JOIN sys.tables t ON t.object_id = ck.parent_object_id
        WHERE t.schema_id = @schema_id
        UNION ALL
        SELECT CONCAT(N'foreign-key ', t.name, N'.', fk.name, N' -> ', OBJECT_NAME(fk.referenced_object_id),
                      N' on-delete=', fk.delete_referential_action_desc COLLATE DATABASE_DEFAULT, N' on-update=', fk.update_referential_action_desc COLLATE DATABASE_DEFAULT,
                      N' columns=', (SELECT STRING_AGG(CONCAT(COL_NAME(fkc.parent_object_id, fkc.parent_column_id), N'->',
                                                              COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id)), N',')
                                        WITHIN GROUP (ORDER BY fkc.constraint_column_id)
                                    FROM sys.foreign_key_columns fkc WHERE fkc.constraint_object_id = fk.object_id))
        FROM sys.foreign_keys fk JOIN sys.tables t ON t.object_id = fk.parent_object_id
        WHERE t.schema_id = @schema_id
        UNION ALL
        SELECT CONCAT(N'index ', t.name, N'.', i.name, N' ', i.type_desc COLLATE DATABASE_DEFAULT, N' unique=', i.is_unique, N' primary-key=', i.is_primary_key,
                      N' unique-constraint=', i.is_unique_constraint, N' filter=', i.filter_definition,
                      N' ignore-dup-key=', i.ignore_dup_key, N' keys=',
                      (SELECT STRING_AGG(CONCAT(COL_NAME(ic.object_id, ic.column_id), CASE WHEN ic.is_descending_key = 1 THEN N' desc' ELSE N'' END), N',')
                            WITHIN GROUP (ORDER BY ic.key_ordinal)
                       FROM sys.index_columns ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0 AND ic.key_ordinal > 0),
                      N' include=',
                      (SELECT STRING_AGG(COL_NAME(ic.object_id, ic.column_id), N',') WITHIN GROUP (ORDER BY ic.column_id)
                       FROM sys.index_columns ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1))
        FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id
        WHERE t.schema_id = @schema_id AND i.type > 0
        UNION ALL
        SELECT CONCAT(N'sequence ', s.name, N' ', TYPE_NAME(s.user_type_id), N' start=', CAST(s.start_value AS nvarchar(40)),
                      N' increment=', CAST(s.increment AS nvarchar(40)), N' min=', CAST(s.minimum_value AS nvarchar(40)),
                      N' max=', CAST(s.maximum_value AS nvarchar(40)), N' cycle=', s.is_cycling, N' cached=', s.is_cached,
                      N' cache=', CAST(s.cache_size AS nvarchar(40)))
        FROM sys.sequences s
        WHERE s.schema_id = @schema_id
        UNION ALL
        SELECT CONCAT(N'schema owner-is-current-user=', CASE WHEN sc.principal_id = DATABASE_PRINCIPAL_ID() THEN 1 ELSE 0 END)
        FROM sys.schemas sc
        WHERE sc.schema_id = @schema_id
        """;

    // Every user object, schema and type of the database outside the schema; SQL Server's own schemas and roles are not.
    private const string _outside =
        """
        SELECT CONCAT(N'object ', o.type_desc COLLATE DATABASE_DEFAULT, N' ', SCHEMA_NAME(o.schema_id), N'.', o.name)
        FROM sys.objects o
        WHERE o.is_ms_shipped = 0 AND o.schema_id <> ISNULL(SCHEMA_ID(@schema), -1)
        UNION ALL
        SELECT CONCAT(N'type ', SCHEMA_NAME(t.schema_id), N'.', t.name)
        FROM sys.types t
        WHERE t.is_user_defined = 1 AND t.schema_id <> ISNULL(SCHEMA_ID(@schema), -1)
        UNION ALL
        SELECT CONCAT(N'schema ', s.name)
        FROM sys.schemas s
        WHERE s.name <> @schema AND s.schema_id < 16384
            AND s.name NOT IN (N'dbo', N'guest', N'INFORMATION_SCHEMA', N'sys')
        """;

    public static async Task<IReadOnlyList<string>> ReadAsync(SqlConnection connection, string schema, CancellationToken ct)
    {
        var lines = await ReadLinesAsync(connection, _snapshot, schema, ct);
        await using var exists = new SqlCommand("SELECT CASE WHEN OBJECT_ID(QUOTENAME(@schema) + N'.store_state', N'U') IS NULL THEN 0 ELSE 1 END", connection);
        exists.Parameters.Add(new SqlParameter("@schema", SqlDbType.NVarChar, 128) { Value = schema });
        if ((int)(await exists.ExecuteScalarAsync(ct))! == 1)
        {
            await using var state = new SqlCommand(
                $"SELECT CONCAT(N'state version=', schema_version, N' maintenance=', maintenance_on) FROM [{schema}].store_state",
                connection);
            await using var reader = await state.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                lines.Add(reader.GetString(0));
            }
        }

        return lines
            .Select(l => l.Replace($"[{schema}].", SchemaToken + ".", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The lines only one snapshot has: "+" for <paramref name="actual"/>'s, "-" for <paramref name="expected"/>'s.</summary>
    public static IReadOnlyList<string> Diff(IReadOnlyList<string> actual, IReadOnlyList<string> expected) =>
        [
            .. actual.Except(expected, StringComparer.Ordinal).Select(l => "+ " + l),
            .. expected.Except(actual, StringComparer.Ordinal).Select(l => "- " + l),
        ];

    public static async Task<IReadOnlyList<string>> ObjectsOutsideAsync(SqlConnection connection, string schema, CancellationToken ct) =>
        (await ReadLinesAsync(connection, _outside, schema, ct)).Order(StringComparer.Ordinal).ToList();

    private static async Task<List<string>> ReadLinesAsync(SqlConnection connection, string sql, string schema, CancellationToken ct)
    {
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add(new SqlParameter("@schema", SqlDbType.NVarChar, 128) { Value = schema });
        var lines = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            lines.Add(reader.GetString(0));
        }

        return lines;
    }
}
