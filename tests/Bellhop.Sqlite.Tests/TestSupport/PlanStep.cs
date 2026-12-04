namespace Bellhop.Sqlite.Tests.TestSupport;

/// <summary>One step of SQLite's <c>EXPLAIN QUERY PLAN</c>: its id, its parent's id and its detail.</summary>
internal sealed record PlanStep(int Id, int Parent, string Detail);
