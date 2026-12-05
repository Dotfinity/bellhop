namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>A row of the bellhop.recurring_occurrences table; <paramref name="JobId"/> is null until it started a job.</summary>
internal sealed record OccurrenceRow(string Name, DateTimeOffset ScheduledFor, string? JobId);
