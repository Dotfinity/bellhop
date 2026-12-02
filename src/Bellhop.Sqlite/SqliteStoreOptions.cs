namespace Bellhop.Sqlite;

/// <summary>Configures the SQLite store, in <c>UseSqlite</c>.</summary>
public sealed class SqliteStoreOptions
{
    /// <summary>
    /// The prefix of every Bellhop table and index name; "bellhop" by default, so the jobs are in <c>bellhop_jobs</c>.
    /// SQLite has no schemas, so the prefix keeps Bellhop's tables apart from the application's in one database file.
    /// </summary>
    /// <remarks>
    /// 1 to 63 lowercase letters a-z, digits or underscores, starting with a letter or an underscore; not <c>sqlite</c>
    /// and not starting with <c>sqlite_</c>, which SQLite keeps for its own tables. Another value fails the host's start
    /// with a message that names this option.
    /// </remarks>
    public string TablePrefix { get; set; } = Sqlite.TablePrefix.Default;
}
