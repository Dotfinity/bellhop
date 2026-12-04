namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>What one node of an M2 cluster does; a node without <see cref="Worker"/> registers the client only.</summary>
[Flags]
internal enum M2Roles
{
    None = 0,
    Worker = 1,
    Dashboard = 2,
    Alerts = 4,
}
