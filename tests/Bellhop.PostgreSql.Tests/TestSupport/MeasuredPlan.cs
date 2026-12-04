namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// A statement's plan as it ran, and the sequential scans the server counted in its transaction while it ran, by table:
/// those of the foreign keys' cascades too, which the plan does not show.
/// </summary>
internal sealed record MeasuredPlan(QueryPlan Plan, IReadOnlyDictionary<string, long> SequentialScans);
