namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// The stores the scenario tests run on: all five, or those <see cref="Variable"/> lists, comma-separated, so a run can leave
/// one out, such as SQL Server on a small machine.
/// </summary>
public static class ScenarioStores
{
    public const string Variable = "BELLHOP_ACCEPTANCE_STORES";

    /// <summary>The selected stores, as theory data.</summary>
    public static TheoryData<ScenarioStore> Selected
    {
        get
        {
            var listed = Environment.GetEnvironmentVariable(Variable);
            if (string.IsNullOrWhiteSpace(listed))
            {
                return [.. Enum.GetValues<ScenarioStore>()];
            }

            var stores = new TheoryData<ScenarioStore>();
            foreach (var name in listed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                stores.Add(Enum.TryParse<ScenarioStore>(name, ignoreCase: true, out var store) && Enum.IsDefined(store)
                    ? store
                    : throw new InvalidOperationException($"{Variable} lists \"{name}\", which is not one of {string.Join(", ", Enum.GetNames<ScenarioStore>())}."));
            }

            return stores;
        }
    }

    /// <summary>
    /// Whether the store runs a cluster of several nodes: two workers, a dashboard node and an alerts node. SQLite runs one
    /// node, since two nodes on one file are unsupported, and the in-memory store one, since its jobs live in its process.
    /// </summary>
    public static bool IsClustered(ScenarioStore store) => store is ScenarioStore.Postgres or ScenarioStore.SqlServer or ScenarioStore.Redis;
}
