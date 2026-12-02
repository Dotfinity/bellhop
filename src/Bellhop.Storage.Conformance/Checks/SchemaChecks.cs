using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// The schema and capabilities a store reports, checked the same way on every store: the suite's store is at the version
/// it expects, migrating it again applies nothing however many nodes migrate at once, and its capabilities never change
/// while it is in use.
/// </summary>
internal static class SchemaChecks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task TheStoredSchema_IsTheExpectedVersion_WhichTheStoreRunsOn_OnEveryNodeAsync(IReadOnlyList<IJobStore> nodes)
    {
        var schema = await nodes[0].GetSchemaAsync(Ct);

        schema.StoredVersion.Should().Be(schema.ExpectedVersion, "the suite's store has its schema in place");
        schema.MinimumVersion.Should().BeInRange(1, schema.ExpectedVersion, "a store runs on its expected version and at most as far back as its minimum");
        foreach (var node in nodes.Skip(1))
        {
            (await node.GetSchemaAsync(Ct)).Should().Be(schema, "every node reads the one schema");
        }

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => nodes[0].GetSchemaAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>
    /// Migrating a store whose schema is current applies nothing, also from <paramref name="callers"/> callers spread over
    /// <paramref name="nodes"/> at once, round after round, and leaves the schema and the jobs it holds as they were.
    /// </summary>
    public static async Task MigratingACurrentSchema_AppliesNothing_AlsoFromManyNodesAtOnce_AndKeepsWhatTheStoreHoldsAsync(
        IReadOnlyList<IJobStore> nodes, int callers, int rounds)
    {
        var store = nodes[0];
        var before = await store.GetSchemaAsync(Ct);
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;

        (await store.MigrateAsync(Ct)).Should().BeEmpty("the stored version is the expected one");
        for (var round = 0; round < rounds; round++)
        {
            using var go = new ManualResetEventSlim();
            var migrations = Enumerable.Range(0, callers)
                .Select(c => Task.Run(
                    async () =>
                    {
                        go.Wait(Ct);
                        return await nodes[c % nodes.Count].MigrateAsync(Ct);
                    },
                    Ct))
                .ToList();
            go.Set();

            (await Task.WhenAll(migrations)).Should().OnlyContain(applied => applied.Count == 0, "round {0}: no node finds a migration missing", round);
        }

        (await store.GetSchemaAsync(Ct)).Should().Be(before, "migrating a current schema changes no version");
        (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Enqueued, "migrating leaves the jobs as they are");

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => store.MigrateAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    public static async Task TheCapabilities_AreTheSameAtEveryRead_OnEveryNodeAsync(IReadOnlyList<IJobStore> nodes)
    {
        var capabilities = await nodes[0].GetCapabilitiesAsync(Ct);

        for (var read = 0; read < 3; read++)
        {
            foreach (var node in nodes)
            {
                (await node.GetCapabilitiesAsync(Ct)).Should().Be(capabilities, "the answer must not change while the store is in use");
            }
        }

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => nodes[0].GetCapabilitiesAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }
}
