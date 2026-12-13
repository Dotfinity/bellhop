using System.Collections.Frozen;
using System.Data.Common;
using Bellhop.Storage;

namespace Bellhop.SqlServer.Storage;

/// <summary>How the SQL Server store's columns read for <see cref="StoreRows"/>: UTC datetime2 times, and arrays and maps as JSON.</summary>
internal readonly struct SqlServerRows : IStoreRows
{
    /// <summary>A datetime2 column, which the store always writes in UTC, as a time with offset zero.</summary>
    public static DateTimeOffset Time(DbDataReader reader, int ordinal) => new(reader.GetDateTime(ordinal).Ticks, TimeSpan.Zero);

    public static TimeSpan[] Ticks(DbDataReader reader, int ordinal) => SqlServerJobStore.Json.ReadTicks(reader.GetString(ordinal));

    public static string[] Strings(DbDataReader reader, int ordinal) => SqlServerJobStore.Json.ReadRequiredStrings(reader.GetString(ordinal));

    public static string?[] NullableStrings(DbDataReader reader, int ordinal) => StoreJson.ReadStrings(reader.GetString(ordinal));

    public static FrozenDictionary<string, string> Map(DbDataReader reader, int ordinal) => SqlServerJobStore.Json.ReadMap(reader.GetString(ordinal));
}
