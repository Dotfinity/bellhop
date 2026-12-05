namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>What one node of a scenario cluster does; a node without <see cref="Worker"/> registers the client only.</summary>
[Flags]
internal enum ScenarioRoles
{
    None = 0,
    Worker = 1,
    Dashboard = 2,
    Alerts = 4,
}
