using Bellhop.PostgreSql.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bellhop.PostgreSql.Tests.TestSupport;

// The test database and the store's internal type, which only this project has: the acceptance run compiles FrozenNow
// without this part.
internal sealed partial class FrozenNow
{
    /// <summary>Installs the function in <paramref name="db"/>, answering the server's now() at the time of the call.</summary>
    public static Task<FrozenNow> InstallAsync(TestDatabase db) => InstallAsync(db.ConnectionString, TestContext.Current.CancellationToken);

    /// <summary>A store whose sessions see <see cref="At"/> as now().</summary>
    public PostgreSqlJobStore CreateStore() => new(ConnectionString, new PostgreSqlStoreOptions(), NullLoggerFactory.Instance);
}
