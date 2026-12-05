namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>A row of the bellhop.recurring_jobs table.</summary>
internal sealed record RecurringRow(string Name, string Schedule, DateTimeOffset? NextRunAt);
