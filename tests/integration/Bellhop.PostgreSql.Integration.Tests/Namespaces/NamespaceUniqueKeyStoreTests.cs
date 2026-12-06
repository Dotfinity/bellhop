using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Namespaces;

/// <summary>
/// Unique keys with several namespaces on one PostgreSQL schema: a key is held per namespace, so one key can be active
/// in every namespace at once, and the one unique index over the key and the namespace of the active jobs decides
/// concurrent creates of a key within each namespace, as it did with one namespace.
/// </summary>
public sealed class NamespaceUniqueKeyStoreTests(PostgresServer server)
{
    private const string _key = "order-42";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NewJob Keyed(string ns, string key = _key, TimeSpan? delay = null) =>
        new("PlainJob", $"{{\"ns\":\"{ns}\"}}", "default", delay: delay, uniqueKey: key);

    [Fact]
    [Trait("Req", "INV-100")]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-125")]
    public async Task OneKey_IsHeldByAnActiveJobInEachNamespaceAtOnce_AndADuplicateInOneAnswersThatNamespacesHolder()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var root = await db.CreateMigratedStoreAsync();
        var a = root.ForNamespace("a");
        var b = root.ForNamespace("b");

        var inDefault = await root.CreateJobAsync(Keyed("default"), "client", Ct);
        var inA = await a.CreateJobAsync(Keyed("a"), "client", Ct);
        var inB = await b.CreateJobAsync(Keyed("b"), "client", Ct);

        new[] { inDefault, inA, inB }.Should().OnlyContain(c => c.Outcome == JobCreationOutcome.Created, "a key held in another namespace is free in this one");
        new[] { inDefault.JobId, inA.JobId, inB.JobId }.Should().OnlyHaveUniqueItems();
        (await a.CreateJobAsync(Keyed("a"), "client", Ct)).Should().BeEquivalentTo(new JobCreation(inA.JobId, JobCreationOutcome.Duplicate));
        (await b.CreateJobAsync(Keyed("b"), "client", Ct)).Should().BeEquivalentTo(new JobCreation(inB.JobId, JobCreationOutcome.Duplicate));
        (await root.CreateJobAsync(Keyed("default"), "client", Ct)).Should().BeEquivalentTo(new JobCreation(inDefault.JobId, JobCreationOutcome.Duplicate));
        (await a.CreateJobsAsync([Keyed("a"), Keyed("a", "order-43")], "client", Ct)).Select(c => c.Outcome)
            .Should().Equal([JobCreationOutcome.Duplicate, JobCreationOutcome.Created], "a bulk create judges keys within its namespace too");
        foreach (var ns in new[] { "default", "a", "b" })
        {
            (await ActiveHoldersAsync(db, ns, _key)).Should().Be(1, "{0} holds the key once", ns);
        }

        (await a.CancelJobAsync(inA.JobId, "operator", Ct)).Should().NotBeNull();
        (await b.CreateJobAsync(Keyed("b"), "client", Ct)).Outcome.Should().Be(JobCreationOutcome.Duplicate, "a's holder ending frees the key in a only");
        (await root.CreateJobAsync(Keyed("default"), "client", Ct)).Outcome.Should().Be(JobCreationOutcome.Duplicate);
        (await a.CreateJobAsync(Keyed("a"), "client", Ct)).Outcome.Should().Be(JobCreationOutcome.Created);
    }

    [Fact]
    [Trait("Req", "INV-100")]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-125")]
    public async Task CreatesOfOneKeyFromSeveralStoresOfTwoNamespacesAtOnce_StoreExactlyOneJobInEach_AndEveryOtherCallAnswersItsNamespacesJob()
    {
        await using var db = await server.CreateDatabaseAsync();
        await (await db.CreateMigratedStoreAsync()).DisposeAsync();
        var creators = new List<(string Namespace, PostgreSqlJobStore Store)>();
        try
        {
            for (var i = 0; i < 12; i++)
            {
                var ns = i % 2 == 0 ? "a" : "b";
                creators.Add((ns, db.CreateStore(namespaceName: ns)));
            }

            for (var round = 0; round < 15; round++)
            {
                var key = $"order-{round}";
                using var barrier = new Barrier(creators.Count);
                var creations = await Task.WhenAll(creators.Select((creator, n) => Task.Run(
                    async () =>
                    {
                        barrier.SignalAndWait(Ct);
                        var job = round % 3 == 0 ? Keyed(creator.Namespace, key, TimeSpan.FromHours(1)) : Keyed(creator.Namespace, key);
                        return (creator.Namespace, Creation: await creator.Store.CreateJobAsync(job, $"{creator.Namespace}-node-{n}", Ct));
                    },
                    Ct)));

                foreach (var ns in new[] { "a", "b" })
                {
                    var own = creations.Where(c => c.Namespace == ns).Select(c => c.Creation).ToList();
                    var created = own.Should().ContainSingle(c => c.Outcome == JobCreationOutcome.Created, "round {0}: one create in {1} stores its job", round, ns).Subject;
                    own.Where(c => c != created).Should().OnlyContain(
                        c => c.Outcome == JobCreationOutcome.Duplicate && c.JobId == created.JobId, "round {0}: every other call of {1} finds {1}'s job", round, ns);
                    (await ActiveHoldersAsync(db, ns, key)).Should().Be(1, "round {0}", round);
                    (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE unique_key = '{key}' AND namespace = '{ns}'")).Should().Be(1, "round {0}", round);
                }

                (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE unique_key = '{key}'")).Should().Be(2, "round {0}: one job in each namespace", round);
            }
        }
        finally
        {
            foreach (var (_, store) in creators)
            {
                await store.DisposeAsync();
            }
        }
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    public async Task Inspection_TheSchemaHasOneUniquePartialIndexOverTheKeyThenTheNamespaceOfTheActiveJobs_UnderTheNameBothReleasesKnow()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        var definition = await db.ScalarAsync<string>(
            "SELECT indexdef FROM pg_indexes WHERE schemaname = 'bellhop' AND tablename = 'jobs' AND indexname = 'jobs_unique_key'");
        var columns = await db.ScalarAsync<string[]>(
            """
            SELECT array_agg(a.attname ORDER BY k.position)
            FROM pg_index AS i
            CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS k(attnum, position)
            JOIN pg_attribute AS a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
            WHERE i.indexrelid = 'bellhop.jobs_unique_key'::regclass
            """);
        var unique = await db.ScalarAsync<bool>(
            "SELECT i.indisunique AND i.indpred IS NOT NULL FROM pg_index AS i WHERE i.indexrelid = 'bellhop.jobs_unique_key'::regclass");

        definition.Should().Be(
            "CREATE UNIQUE INDEX jobs_unique_key ON bellhop.jobs USING btree (unique_key, namespace) " +
            "WHERE ((unique_key IS NOT NULL) AND (state = ANY (ARRAY[0, 1, 2, 4, 7, 8])))",
            "the active states: Scheduled, Enqueued, Processing, Failed, Awaiting, Unroutable");
        columns.Should().Equal(["unique_key", "namespace"], "the key leads, so the release before's lookup of a holder by key alone is an index probe");
        unique.Should().BeTrue();
        (await db.ScalarAsync<long>(
                """
                SELECT count(*) FROM pg_index AS i
                WHERE i.indrelid = 'bellhop.jobs'::regclass AND i.indisunique
                    AND (SELECT attnum FROM pg_attribute WHERE attrelid = i.indrelid AND attname = 'unique_key') = ANY (i.indkey::smallint[])
                """))
            .Should().Be(1, "no other unique index over the key is left, which would hold it across namespaces");
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "INV-125")]
    public async Task TheIndex_RefusesASecondActiveHolderWrittenBySqlInTheSameNamespace_ButAcceptsOneInAnotherNamespace()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var root = await db.CreateMigratedStoreAsync();
        var orders = root.ForNamespace("orders");
        var billing = root.ForNamespace("billing");
        var holder = (await orders.CreateJobAsync(Keyed("orders"), "client", Ct)).JobId;
        var sameNamespace = (await orders.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var otherNamespace = (await billing.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;

        var refused = await FluentActions.Awaiting(() => db.ExecuteAsync(
                $"UPDATE bellhop.jobs SET unique_key = '{_key}' WHERE id = {PostgresJobs.Number(sameNamespace)}"))
            .Should().ThrowAsync<PostgresException>();
        await db.ExecuteAsync($"UPDATE bellhop.jobs SET unique_key = '{_key}' WHERE id = {PostgresJobs.Number(otherNamespace)}");

        (refused.Which.SqlState, refused.Which.SchemaName, refused.Which.ConstraintName)
            .Should().Be((PostgresErrorCodes.UniqueViolation, "bellhop", "jobs_unique_key"), "the store tells a lost race on a key by this name");
        (await ActiveHoldersAsync(db, "orders", _key)).Should().Be(1);
        (await ActiveHoldersAsync(db, "billing", _key)).Should().Be(1, "billing's holder is accepted beside orders'");
        (await orders.GetJobAsync(holder, Ct))!.State.Should().Be(JobState.Enqueued);
        (await billing.CreateJobAsync(Keyed("billing"), "client", Ct)).Should().BeEquivalentTo(
            new JobCreation(otherNamespace, JobCreationOutcome.Duplicate), "billing's create finds billing's holder");
        (await orders.CreateJobAsync(Keyed("orders"), "client", Ct)).Should().BeEquivalentTo(new JobCreation(holder, JobCreationOutcome.Duplicate));

        var moved = await FluentActions.Awaiting(() => db.ExecuteAsync(
                $"UPDATE bellhop.jobs SET namespace = 'orders' WHERE id = {PostgresJobs.Number(otherNamespace)}"))
            .Should().ThrowAsync<PostgresException>("moving billing's holder into orders would make a second holder there");
        moved.Which.ConstraintName.Should().Be("jobs_unique_key");
    }

    private static Task<long> ActiveHoldersAsync(TestDatabase db, string ns, string key) =>
        db.ScalarAsync<long>(
            $"SELECT count(*) FROM bellhop.jobs WHERE unique_key = '{key}' AND namespace = '{ns}' AND state IN " +
            $"({(int)JobState.Scheduled}, {(int)JobState.Enqueued}, {(int)JobState.Processing}, {(int)JobState.Failed}, {(int)JobState.Awaiting}, {(int)JobState.Unroutable})");
}
