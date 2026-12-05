using Bellhop.Jobs;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>A job as a node of the upgrade app read it through <see cref="IJobClient.GetAsync"/>.</summary>
internal sealed record JobRead(
    string Id,
    string Name,
    string Queue,
    JobState State,
    int Attempt,
    string Payload,
    DateTimeOffset? ScheduledAt,
    DateTimeOffset? RetryAt,
    DateTimeOffset? LeaseExpiresAt,
    string? ParentId);
