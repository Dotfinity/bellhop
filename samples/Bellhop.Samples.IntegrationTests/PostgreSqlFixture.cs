using Testcontainers.PostgreSql;

namespace Bellhop.Samples.IntegrationTests;

/// <summary>A PostgreSQL server in Docker, started once for the test class that uses it and removed after it.</summary>
public sealed class PostgreSqlFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:18-alpine").Build();

    /// <summary>The connection string of the server's database, for Bellhop's store and the application's tables.</summary>
    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync() => await _container.StartAsync(TestContext.Current.CancellationToken);

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
