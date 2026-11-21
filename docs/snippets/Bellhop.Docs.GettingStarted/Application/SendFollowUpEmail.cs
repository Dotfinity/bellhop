using Bellhop.Jobs;

/// <summary>The follow-up the page schedules; its handler is the application's, not shown on the page.</summary>
public sealed record SendFollowUpEmail(Guid UserId) : IJob;
