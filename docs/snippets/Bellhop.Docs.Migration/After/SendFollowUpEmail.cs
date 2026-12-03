using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Docs.Migration.After;

/// <summary>Sends a user's follow-up email, as the delayed job snippet's job.</summary>
/// <param name="UserId">The user.</param>
[JobName("send-follow-up-email")]
public sealed record SendFollowUpEmail(Guid UserId) : IJob;
