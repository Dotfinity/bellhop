using System.Globalization;
using Bellhop.Acceptance.Tests.Setup;
using Bellhop.Jobs;
using Bellhop.Storage;
using Npgsql;

namespace Bellhop.Acceptance.Tests.Compatibility;

/// <summary>
/// A rolling upgrade, frozen half way: a store whose schema the previous build created, with nodes of that build and of
/// the build under test running side by side on it, the new ones with AutoMigrate off. Each build's nodes claim and
/// complete the jobs the other's enqueue, the conformance suite passes on stores of that schema while they run, and the
/// stored schema version is still the previous build's at the end.
/// </summary>
/// <remarks>
/// The previous build is the commit <see cref="PreviousPackages.Variable"/> names, packed by the test: before a release is
/// published, the adjacent build stands in for one. The worker app is built against each build's packages. The suite
/// runs on databases copied from a template whose schema a node of the previous build created.
/// </remarks>
public sealed class MixedVersionTests(DemoApps apps)
{
    private const string _template = "schema_previous";
    private const string _templateVariable = "BELLHOP_CONFORMANCE_TEMPLATE";

    // Each build's node drains a queue of its own, which only the other build's node enqueues to, and both share the
    // default queue, where the recurring job the app declares runs.
    private const string _forPrevious = "for-previous";
    private const string _forCurrent = "for-current";
    private const int _eachWay = 3;

    private static CancellationToken Ct => AcceptanceRun.Ct;

    [Fact]
    [Trait("Req", "NFR-18")]
    [Trait("Req", "REQ-23")]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-37")]
    public async Task NodesOfThePreviousBuildAndOfThisOne_OnThePreviousSchema_RunEachOthersJobs_TheSuitePassesBesideThem_AndTheSchemaStays()
    {
        await using var cluster = await AcceptanceCluster.StartAsync(apps, "mixed-versions");
        var (previous, previousWorker) = await apps.GetPreviousWorkerAsync();
        var currentWorker = await apps.GetAsync(DemoApps.Worker);
        var conformance = await apps.GetConformanceAsync();
        previous.Version.Should().NotBe(apps.Version, "the previous build's packages are never taken for the ones under test");
        await RecordPreviousBuildAsync(cluster.Records, previous);

        var schema = await MakeTemplateAsync(cluster, previousWorker);

        var previousNode = await cluster.StartNodeAsync(previousWorker, "previous", Queues(_forPrevious));
        var previousRunning = await previousNode.WaitForEventAsync(1004, "logs that its node runs");
        previousRunning.State["SchemaVersion"].Should().Be(schema, "the previous build migrates the shared database to its schema, as it did the template");
        previousNode.Logs.Should().Contain(l => l.IsBellhop && l.EventId == 1008, "the previous build's node creates the shared database's schema");

        var currentNode = await cluster.StartNodeAsync(currentWorker, "current", ["--Bellhop:AutoMigrate=false", .. Queues(_forCurrent)], ready: false);
        var started = await currentNode.WaitForLogAsync(l => l.IsBellhop && l.EventId is 1004 or 1002, "logs that its node runs, or that it failed to start", TimeSpan.FromSeconds(90));
        if (started.EventId == 1002)
        {
            var reason = (started.Error ?? "no exception logged").Split('\n')[0].Replace(cluster.Postgres.Password, "<password>", StringComparison.Ordinal);
            Assert.Fail(
                $"The build under test ({apps.Version}) does not run with AutoMigrate off on schema version {schema}, which the previous build " +
                $"({previous.Version}, {previous.Reference} = {previous.Commit}) created, so the two cannot run side by side in a rolling upgrade. " +
                $"Its node failed to start: {reason}");
        }

        await currentNode.WaitReadyAsync(web: false);
        started.State["SchemaVersion"].Should().Be(schema, "the build under test runs on the previous build's schema as it is");
        currentNode.Logs.Should().NotContain(l => l.IsBellhop && l.EventId == 1008, "a node with AutoMigrate off migrates nothing");
        await File.AppendAllLinesAsync(
            Path.Combine(cluster.Records, "previous-build.txt"),
            [$"schema version {schema}; the build under test expects version {started.State["ExpectedSchemaVersion"]}"],
            Ct);

        await ExchangeAsync(cluster, previousNode, currentNode, "before the suite");

        var suite = Directory.CreateDirectory(Path.Combine(cluster.Records, "suite")).FullName;
        await ConformanceSuiteFromPackagesTests.RequireSuitePassesAsync(
            apps, conformance, cluster.Postgres, suite, new Dictionary<string, string> { [_templateVariable] = _template }, ["Postgres"]);

        await ExchangeAsync(cluster, previousNode, currentNode, "after the suite");

        foreach (var node in new[] { previousNode, currentNode })
        {
            (await node.StopAsync()).Should().Be(0, "{0} stops gracefully", node.Name);
            node.Logs.Should().NotContain(l => l.IsBellhop && (l.Level == "Error" || l.Level == "Critical"), "{0} runs beside the other build without an error", node.Name);
        }

        (await cluster.Rows.SchemaVersionAsync()).ToString(CultureInfo.InvariantCulture)
            .Should().Be(schema, "no node of the build under test migrated the shared database");
        cluster.ShouldNotHaveLeakedSecrets();
    }

    private static string[] Queues(string own) => [$"--Bellhop:Worker:Queues:0={own}", "--Bellhop:Worker:Queues:1=default"];

    // Both builds' text for the record, and the test's output, which says when both builds come from one source tree.
    private static async Task RecordPreviousBuildAsync(string records, PreviousPackages previous)
    {
        var lines = new List<string>
        {
            $"previous build: {previous.Reference} = {previous.Commit}, packed as {previous.Version} in {previous.PackTime:mm\\:ss}",
        };
        if (previous.SameTreeAsHead)
        {
            lines.Add($"{previous.Reference} has the same files as HEAD: both builds come from one source tree, so the run checks no change between them.");
        }

        foreach (var line in lines)
        {
            TestContext.Current.TestOutputHelper?.WriteLine(line);
        }

        await File.WriteAllLinesAsync(Path.Combine(records, "previous-build.txt"), lines, Ct);
    }

    /// <summary>
    /// The template the suite's databases are copied from: an empty database whose schema a node of the previous build
    /// created, with AutoMigrate on, and stopped. What the node stored while it ran, such as its heartbeat and the app's
    /// recurring job, is removed, so a copy is the store a migration alone leaves. Nothing may stay connected to it.
    /// </summary>
    /// <returns>The schema version, as text.</returns>
    private static async Task<string> MakeTemplateAsync(AcceptanceCluster cluster, BuiltApp previousWorker)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(await cluster.Postgres.CreateDatabaseAsync(_template)) { Pooling = false }.ConnectionString;
        var maker = await cluster.StartNodeAsync(previousWorker, "previous-template", connectionString: connectionString);
        var running = await maker.WaitForEventAsync(1004, "logs that its node runs");
        maker.Logs.Should().Contain(l => l.IsBellhop && l.EventId == 1008, "the previous build's node creates the template's schema");
        (await maker.StopAsync()).Should().Be(0, "the template's node stops gracefully, closing its sessions");
        var schema = running.State["SchemaVersion"];
        running.State["ExpectedSchemaVersion"].Should().Be(schema, "the previous build migrates to the version it expects");

        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(Ct);
            await using var clear = new NpgsqlCommand(
                """
                DO $$
                DECLARE r record;
                BEGIN
                    FOR r IN
                        SELECT c.relname, c.relkind FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                        WHERE n.nspname = 'bellhop' AND c.relkind IN ('r', 'p', 'S') AND c.relname <> 'store_state'
                    LOOP
                        IF r.relkind = 'S' THEN
                            EXECUTE format('ALTER SEQUENCE bellhop.%I RESTART', r.relname);
                        ELSE
                            EXECUTE format('TRUNCATE bellhop.%I RESTART IDENTITY CASCADE', r.relname);
                        END IF;
                    END LOOP;
                END
                $$
                """,
                connection);
            await clear.ExecuteNonQueryAsync(Ct);
        }

        (await new StoreRows(connectionString).SchemaVersionAsync()).ToString(CultureInfo.InvariantCulture)
            .Should().Be(schema, "clearing the node's rows keeps the schema version");

        await using (var server = new NpgsqlConnection(cluster.Postgres.ConnectionString()))
        {
            await server.OpenAsync(Ct);
            await using var seal = new NpgsqlCommand($"ALTER DATABASE {_template} WITH IS_TEMPLATE true ALLOW_CONNECTIONS false", server);
            await seal.ExecuteNonQueryAsync(Ct);
        }

        return schema;
    }

    /// <summary>
    /// Each build's node enqueues to the queue only the other build's node drains; every job succeeds, and its history
    /// shows the one node that created it and the other that claimed and completed it.
    /// </summary>
    private static async Task ExchangeAsync(AcceptanceCluster cluster, NodeProcess previousNode, NodeProcess currentNode, string round)
    {
        var jobs = new List<(string Job, NodeProcess Creator, NodeProcess Runner)>();
        for (var i = 0; i < _eachWay; i++)
        {
            jobs.Add((await previousNode.CreateAsync($"enqueue-to {_forCurrent} from-previous-{i}"), previousNode, currentNode));
            jobs.Add((await currentNode.CreateAsync($"enqueue-to {_forPrevious} from-current-{i}"), currentNode, previousNode));
        }

        var record = new List<string>();
        foreach (var (job, creator, runner) in jobs)
        {
            await cluster.Rows.UntilStateAsync(job, JobState.Succeeded, TimeSpan.FromSeconds(60));
            var history = await cluster.Rows.TransitionsAsync(job);
            history[0].Reason.Should().Be(JobTransitionReason.Created);
            history[0].Node.Should().Contain($":{creator.Id}:", "{0} created job {1} {2}", creator.Name, job, round);
            history.Where(t => t.Reason == JobTransitionReason.Claimed).Select(t => t.Node).Should().ContainSingle()
                .Which.Should().Contain($":{runner.Id}:", "{0} claims the job {1} created {2}", runner.Name, creator.Name, round);
            history[^1].Reason.Should().Be(JobTransitionReason.Succeeded);
            history[^1].Node.Should().Contain($":{runner.Id}:", "{0} completes it", runner.Name);
            record.Add($"{round}: job {job} created by {creator.Name}, claimed and completed by {runner.Name}");
        }

        await File.AppendAllLinesAsync(Path.Combine(cluster.Records, "exchange.txt"), record, Ct);
    }
}
