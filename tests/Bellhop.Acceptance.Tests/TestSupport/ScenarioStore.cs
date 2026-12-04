namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>A store the scenario run runs on; its name is the scenario app's Scenario:Store value.</summary>
public enum ScenarioStore
{
    InMemory,
    Postgres,
    SqlServer,
    Sqlite,
    Redis,
}
