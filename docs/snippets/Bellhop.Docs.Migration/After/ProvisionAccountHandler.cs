using Bellhop.Jobs;

namespace Bellhop.Docs.Migration.After;

/// <summary>Creates a new user's account through the application's account service.</summary>
/// <param name="accounts">The application's account service.</param>
public sealed class ProvisionAccountHandler(IAccountProvisioner accounts) : IJobHandler<ProvisionAccount>
{
    /// <inheritdoc />
    public Task HandleAsync(ProvisionAccount job, JobContext ctx, CancellationToken ct)
        => accounts.ProvisionAsync(job.UserId, ct);
}
