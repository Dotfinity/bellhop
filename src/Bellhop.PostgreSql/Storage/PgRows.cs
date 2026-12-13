using System.Collections.Frozen;
using System.Data.Common;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Storage;

/// <summary>How the PostgreSQL store's columns read for <see cref="StoreRows"/>: timestamptz times, native arrays and jsonb maps.</summary>
internal readonly struct PgRows : IStoreRows
{
    private static readonly StoreJson _json = new("PostgreSQL");

    public static DateTimeOffset Time(DbDataReader reader, int ordinal) => reader.GetFieldValue<DateTimeOffset>(ordinal);

    public static TimeSpan[] Ticks(DbDataReader reader, int ordinal) =>
        Array.ConvertAll(reader.GetFieldValue<long[]>(ordinal), TimeSpan.FromTicks);

    public static string[] Strings(DbDataReader reader, int ordinal) => reader.GetFieldValue<string[]>(ordinal);

    public static string?[] NullableStrings(DbDataReader reader, int ordinal) => reader.GetFieldValue<string?[]>(ordinal);

    public static FrozenDictionary<string, string> Map(DbDataReader reader, int ordinal) => _json.ReadMap(reader.GetString(ordinal));
}
