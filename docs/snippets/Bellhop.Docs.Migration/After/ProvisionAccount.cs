using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Docs.Migration.After;

/// <summary>Creates a new user's account, as the continuation snippet's parent job.</summary>
/// <param name="UserId">The user.</param>
[JobName("provision-account")]
public sealed record ProvisionAccount(Guid UserId) : IJob;
