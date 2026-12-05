using Bellhop.Jobs;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>A row of the bellhop.jobs table.</summary>
internal sealed record JobRow(
    string Id,
    string Name,
    JobState State,
    int Attempt,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ScheduledAt,
    string? LeaseOwner,
    DateTimeOffset? LeaseExpiresAt);
