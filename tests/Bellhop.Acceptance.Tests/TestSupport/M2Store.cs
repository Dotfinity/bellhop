namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>A store the M2 run runs on; its name is the M2 app's M2:Store value.</summary>
public enum M2Store
{
    InMemory,
    Postgres,
    SqlServer,
    Sqlite,
    Redis,
}
