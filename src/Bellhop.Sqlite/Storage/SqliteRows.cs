using System.Collections.Frozen;
using System.Data.Common;
using Bellhop.Storage;

namespace Bellhop.Sqlite.Storage;

/// <summary>How the SQLite store's columns read for <see cref="StoreRows"/>: times as UTC ticks, and arrays and maps as JSON.</summary>
internal readonly struct SqliteRows : IStoreRows
{
    /// <summary>A time column: UTC ticks.</summary>
    public static DateTimeOffset Time(DbDataReader reader, int ordinal) => new(reader.GetInt64(ordinal), TimeSpan.Zero);

    public static TimeSpan[] Ticks(DbDataReader reader, int ordinal) => SqliteJobStore.Json.ReadTicks(reader.GetString(ordinal));

    public static string[] Strings(DbDataReader reader, int ordinal) => SqliteJobStore.Json.ReadRequiredStrings(reader.GetString(ordinal));

    public static string?[] NullableStrings(DbDataReader reader, int ordinal) => StoreJson.ReadStrings(reader.GetString(ordinal));

    public static FrozenDictionary<string, string> Map(DbDataReader reader, int ordinal) => SqliteJobStore.Json.ReadMap(reader.GetString(ordinal));
}
