using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Docs.Migration.After;

#region bellhop-job
[JobName("send-welcome-email")]
public sealed record SendWelcomeEmail(Guid UserId) : IJob;
#endregion
