using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>The secondary index on the PostgreSQL store.</summary>
public sealed class JobIndexStoreTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-32")]
    public async Task Entries_AreAddedAndRemovedOnce_CountedAndPagedInOrdinalIdOrder_UnderTheirIndexAndValueOnly()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        JobId[] ids = [new("joba"), new("job_b"), new("job-c"), new("job1")];

        foreach (var id in ids)
        {
            (await store.AddAsync(id, "customer", "42", Ct)).Should().BeTrue();
        }

        (await store.AddAsync(ids[0], "customer", "42", Ct)).Should().BeFalse("the entry exists");
        (await store.AddAsync(ids[0], "customer", "7", Ct)).Should().BeTrue();
        (await store.AddAsync(ids[0], "tenant", "42", Ct)).Should().BeTrue();
        (await store.AddAsync(ids[1], "customer", " ", Ct)).Should().BeTrue("a value may be blank");

        var first = await store.QueryAsync("customer", "42", new JobIndexPage(2), Ct);
        var rest = await store.QueryAsync("customer", "42", new JobIndexPage(2, first[^1]), Ct);
        first.Should().Equal(new JobId("job-c"), new JobId("job1"));
        rest.Should().Equal(new JobId("job_b"), new JobId("joba"));
        (await store.QueryAsync("customer", "42", new JobIndexPage(10, new JobId("job0")), Ct)).Should().Equal(new JobId("job1"), new JobId("job_b"), new JobId("joba"));
        (await store.CountAsync("customer", "42", Ct)).Should().Be(4);
        (await store.CountAsync("customer", " ", Ct)).Should().Be(1);

        (await store.RemoveAsync(ids[0], "customer", "42", Ct)).Should().BeTrue();
        (await store.RemoveAsync(ids[0], "customer", "42", Ct)).Should().BeFalse("the entry is gone");

        (await store.QueryAsync("customer", "42", new JobIndexPage(10), Ct)).Should().NotContain(ids[0]);
        (await store.QueryAsync("customer", "7", new JobIndexPage(10), Ct)).Should().Equal(ids[0]);
        (await store.QueryAsync("tenant", "42", new JobIndexPage(10), Ct)).Should().Equal(ids[0]);
        (await store.CountAsync("customer", "42", Ct)).Should().Be(3);
    }
}
