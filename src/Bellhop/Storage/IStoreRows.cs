using System.Collections.Frozen;
using System.Data.Common;

namespace Bellhop.Storage;

/// <summary>
/// How a SQL store reads the columns whose types differ between databases, for <see cref="StoreRows"/>: each store
/// implements it on an empty struct, so the shared mappers bind to it without reflection or virtual calls.
/// </summary>
internal interface IStoreRows
{
    /// <summary>Reads a time column, which is never null.</summary>
    static abstract DateTimeOffset Time(DbDataReader reader, int ordinal);

    /// <summary>Reads a column of durations, kept as tick counts.</summary>
    static abstract TimeSpan[] Ticks(DbDataReader reader, int ordinal);

    /// <summary>Reads a column of texts none of which is null.</summary>
    static abstract string[] Strings(DbDataReader reader, int ordinal);

    /// <summary>Reads a column of texts some of which may be null.</summary>
    static abstract string?[] NullableStrings(DbDataReader reader, int ordinal);

    /// <summary>Reads a column of a JSON object whose values are texts.</summary>
    static abstract FrozenDictionary<string, string> Map(DbDataReader reader, int ordinal);
}
