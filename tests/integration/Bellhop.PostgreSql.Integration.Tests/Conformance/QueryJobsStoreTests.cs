using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store's jobs-list read, which the dashboard's jobs list pages through: it runs the conformance suite's
/// <see cref="QueryJobsConformance"/>, each test on a database of its own, and the case after it reads the list as a
/// login that may not read a job's payload or parameters.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class QueryJobsStoreTests(PostgresServer server) : QueryJobsConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);

    [Fact]
    [Trait("Req", "REQ-308")]
    public async Task TheListRead_ReadsNoPayloadOrParameters_SoALoginThatMayNotReadThemStillListsEveryJob()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var postgres = await PostgresConformanceStore.CreateAsync(server);
        var s = new ConformanceQueryStore(postgres);
        var parent = await s.CreateAsync(JobState.Succeeded, parameters: new Dictionary<string, string> { ["step"] = "2" });
        var child = await s.CreateAsync(parentId: parent);
        await s.Store.AddAsync(child, IJobIndex.TagIndex, "vip", ct);
        await s.Store.AddAsync(child, IJobIndex.CorrelationIdIndex, "order-7", ct);

        // The server refuses a statement that reads a column the login has no SELECT on, so what the list reads is exact.
        var role = $"summary_{Guid.NewGuid():N}"[..24];
        await postgres.Db.ExecuteAsync(
            $"""
            CREATE ROLE {role} LOGIN PASSWORD '{SecretScan.CanaryPassword}';
            GRANT CONNECT ON DATABASE {postgres.Db.Name} TO {role};
            GRANT USAGE ON SCHEMA bellhop TO {role};
            GRANT SELECT ON ALL TABLES IN SCHEMA bellhop TO {role};
            REVOKE SELECT ON bellhop.jobs FROM {role};
            DO $$
            BEGIN
                EXECUTE (
                    SELECT format('GRANT SELECT (%s) ON bellhop.jobs TO {role}', string_agg(quote_ident(column_name), ', '))
                    FROM information_schema.columns
                    WHERE table_schema = 'bellhop' AND table_name = 'jobs' AND column_name NOT IN ('payload', 'parameters'));
            END
            $$;
            """);
        try
        {
            await using var withheld = new PostgreSqlJobStore(
                StatementStatistics.ConnectionStringOf(postgres.Db, role), new PostgreSqlStoreOptions(), NullLoggerFactory.Instance);

            var all = await withheld.QueryJobsAsync(new JobQuery(), new JobIndexPage(JobIndexPage.MaxSize), ct);
            var matched = await withheld.QueryJobsAsync(
                new JobQuery(JobState.Enqueued, ["PlainJob"], "default", "vip", "order-7", parent, JobNode.Start, JobNode.Start.AddDays(1)),
                new JobIndexPage(JobIndexPage.MaxSize),
                ct);
            var detail = () => withheld.GetJobAsync(parent, ct);

            all.Select(j => j.Id).Should().Equal(child, parent);
            matched.Select(j => j.Id).Should().Equal([child], "every criterion is read without the payload or parameters too");
            (await detail.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(
                PostgresErrorCodes.InsufficientPrivilege, "the login may not read a job's payload, which GetJobAsync reads");
        }
        finally
        {
            await StatementStatistics.DropRoleAsync(postgres.Db, role);
        }
    }
}
