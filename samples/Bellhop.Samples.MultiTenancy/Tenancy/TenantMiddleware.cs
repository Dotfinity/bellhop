using Bellhop;
using Bellhop.Execution;

namespace Bellhop.Samples.MultiTenancy.Tenancy;

/// <summary>
/// Runs each job for the tenant its <see cref="TenantTag"/> names: it sets the execution scope's
/// <see cref="TenantContext"/>, which the handler shares, before the handler runs.
/// </summary>
public sealed class TenantMiddleware(TenantContext tenant) : IJobMiddleware
{
    /// <inheritdoc />
    public Task InvokeAsync(JobExecutionContext ctx, JobExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(next);

        var tenantTags = ctx.Context.Tags.Where(tag => tag.StartsWith(TenantTag.Prefix, StringComparison.Ordinal)).ToList();

        // A job that names no tenant, or two, must not run as some tenant. Retrying would not change its tags, so it is
        // dead-lettered at once, without running the handler.
        if (tenantTags.Count != 1 || !TenantTag.TryParse(tenantTags[0], out var tenantId))
        {
            throw new PermanentJobFailureException(
                $"The job needs exactly one valid {TenantTag.Prefix}<id> tag to run, and has {tenantTags.Count} tenant " +
                "tags, so it was not run.");
        }

        tenant.Set(tenantId);
        return next(ctx);
    }
}
